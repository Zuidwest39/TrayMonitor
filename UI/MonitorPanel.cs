using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.Globalization;
using TrayMonitor.Interop;
using TrayMonitor.Sensors;

namespace TrayMonitor.UI;

internal enum PanelPage
{
    Main,
    SensorsInfo,
}

internal enum HoverTarget
{
    None,
    Info,
    Pin,
    Close,
    Back,
    Done,
}

internal enum BarIconKind
{
    CpuCore,
    GpuCore,
    SystemMemory,
    VideoMemory,
}

/// <summary>
/// Compact borderless popup anchored above the taskbar. Custom painted for a small footprint.
/// </summary>
internal sealed class MonitorPanel : Form
{
    public const int LogicalWidth = 280;
    public const int MainHeight = 186;
    public const int InfoHeight = 338;

    private const int CardLeft = 8;
    private const int CardWidth = LogicalWidth - CardLeft * 2; // 264
    private const int CardHeight = 72;
    private const int CardGap = 6;
    private const int CardTop = 28;
    private const int CardPadX = 12;
    private const float StatBarHeight = 4.5f;
    private const float StatTextWidth = 36f;
    private const float StatBarGap = 8f;
    private const float BarIconSize = 12f;
    private const float BarIconGap = 6f;

    private static readonly Color CalloutIconBg = Color.FromArgb(0x3A, 0x30, 0x1D);
    private static readonly Color CalloutIconBorder = Color.FromArgb(0x78, 0x5C, 0x24);
    private static readonly Color FanChipBg = Color.FromArgb(0x24, 0x2D, 0x3B);
    private static readonly Color FanChipText = Color.FromArgb(0xA8, 0xB6, 0xC8);

    private readonly bool _useDwmCorners;

    // Fonts are specified in logical pixels and converted to points, so GDI scales them with monitor DPI.
    private readonly Font _fontHeader = Theme.SemiFont(12.5f);
    private readonly Font _fontCardTitle = Theme.SemiFont(12f);
    private readonly Font _fontDevice = Theme.UiFont(10.25f);
    private readonly Font _fontFan = Theme.UiFont(9.25f);
    private readonly Font _fontTemp = Theme.SemiFont(22f);
    private readonly Font _fontTempUnit = Theme.SemiFont(10.25f);
    private readonly Font _fontLoadValue = Theme.SemiFont(11.5f);
    private readonly Font _fontInfoSubtitle = Theme.UiFont(10f);
    private readonly Font _fontSection = Theme.SemiFont(10.25f);
    private readonly Font _fontSource = Theme.UiFont(10f);
    private readonly Font _fontCalloutTitle = Theme.SemiFont(11.5f);
    private readonly Font _fontCalloutBody = Theme.UiFont(10f);
    private readonly Font _fontStatusLabel = Theme.SemiFont(11.5f);
    private readonly Font _fontStatusValue = Theme.SemiFont(11.5f);
    private readonly Font _fontStatusSource = Theme.UiFont(10f);
    private readonly Font _fontButton = Theme.SemiFont(11.5f);
    private readonly Font _fontGlyph = new("Segoe MDL2 Assets", 10.25f, FontStyle.Regular, GraphicsUnit.Point);

    private readonly RectangleF _rectClose = new(LogicalWidth - 10 - 22, 3, 22, 22);
    private readonly RectangleF _rectPin = new(LogicalWidth - 10 - 22 - 2 - 22, 3, 22, 22);
    private readonly RectangleF _rectInfo = new(LogicalWidth - 10 - 22 - 2 - 22 - 2 - 22, 3, 22, 22);
    private readonly RectangleF _rectBack = new(6, 3, 24, 22);
    private readonly RectangleF _rectDone = new(LogicalWidth - 12 - 92, 300, 92, 28);

    private SensorSnapshot _snapshot;
    private PanelPage _page = PanelPage.Main;
    private bool _pinned;
    private int _opacityPercent = 100;
    private Point? _savedLocation;
    private HoverTarget _hover = HoverTarget.None;
    private float _scale = 1f;
    private float _paintScale = 1f;
    private long _lastDeactivateHideTick;
    private bool _activatedOnce;
    private bool _dragging;
    private bool _dragMoved;
    private bool _suppressClick;
    private Point _dragStartCursor;
    private Point _dragStartLocation;

    public event Action<bool>? PinnedChanged;

    /// <summary>Raised after the user moves the panel while it is pinned (raises the new screen position).</summary>
    public event Action<Point>? LocationCommitted;

    [System.ComponentModel.Browsable(false)]
    [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    public bool Pinned
    {
        get => _pinned;
        set
        {
            if (_pinned == value)
            {
                return;
            }

            _pinned = value;
            if (IsHandleCreated && !IsDisposed)
            {
                Invalidate();
            }

            PinnedChanged?.Invoke(value);
        }
    }

    /// <summary>Saved top-left position used by the pinned desktop panel; null means default bottom-right.</summary>
    [System.ComponentModel.Browsable(false)]
    [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    public Point? SavedLocation
    {
        get => _savedLocation;
        set => _savedLocation = value;
    }

    /// <summary>Panel opacity in percent (50..100). Lower values make TempPanel translucent.</summary>
    [System.ComponentModel.Browsable(false)]
    [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    public int OpacityPercent
    {
        get => _opacityPercent;
        set
        {
            int clamped = Math.Clamp(value, 50, 100);
            if (_opacityPercent == clamped)
            {
                return;
            }

            _opacityPercent = clamped;
            Opacity = clamped / 100.0;
            if (IsHandleCreated && !IsDisposed)
            {
                Invalidate();
            }
        }
    }

    /// <summary>Whether the panel stays above regular windows (WS_EX_TOPMOST).</summary>
    [System.ComponentModel.Browsable(false)]
    [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    public bool AlwaysOnTop
    {
        get => TopMost;
        set
        {
            if (TopMost != value)
            {
                TopMost = value;
            }
        }
    }

    public long LastDeactivateHideTick => Volatile.Read(ref _lastDeactivateHideTick);

    public MonitorPanel(
        SensorSnapshot initialSnapshot,
        bool pinned,
        int opacityPercent,
        bool topMost,
        Point? savedLocation = null)
    {
        _snapshot = initialSnapshot;
        _pinned = pinned;
        _savedLocation = savedLocation;

        _useDwmCorners = OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000);
        _scale = 1f;

        SetStyle(ControlStyles.UserPaint
            | ControlStyles.AllPaintingInWmPaint
            | ControlStyles.OptimizedDoubleBuffer
            | ControlStyles.ResizeRedraw, true);

        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        TopMost = topMost;
        StartPosition = FormStartPosition.Manual;
        AutoScaleMode = AutoScaleMode.None;
        KeyPreview = true;
        BackColor = Theme.Bg;
        Text = "TrayMonitor";
        DoubleBuffered = true;
        OpacityPercent = opacityPercent;
        Size = LogicalSize(_page);
        UpdateRoundedRegion();
    }

    protected override CreateParams CreateParams
    {
        get
        {
            CreateParams cp = base.CreateParams;
            cp.ExStyle |= 0x00000080; // WS_EX_TOOLWINDOW — no taskbar button, no Alt+Tab entry
            cp.ClassStyle |= 0x00020000; // CS_DROPSHADOW
            return cp;
        }
    }

    protected override bool ShowWithoutActivation => false;

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        if (_useDwmCorners)
        {
            try
            {
                int preference = NativeMethods.DWMWCP_ROUND;
                NativeMethods.DwmSetWindowAttribute(Handle, NativeMethods.DWMWA_WINDOW_CORNER_PREFERENCE, ref preference, sizeof(int));
            }
            catch
            {
                // DWM is optional; the window simply stays square if this fails.
            }
        }

        UpdateRoundedRegion();
    }

    protected override void OnDpiChanged(DpiChangedEventArgs e)
    {
        base.OnDpiChanged(e);

        float newScale = e.DeviceDpiNew / 96f;
        if (Math.Abs(newScale - _scale) < 0.001f)
        {
            UpdateRoundedRegion();
            return;
        }

        _scale = newScale;
        Size = LogicalSize(_page, _scale);
        UpdateRoundedRegion();

        if (Visible)
        {
            Screen screen = Screen.FromRectangle(e.SuggestedRectangle);
            PositionSavedOrOnScreen(screen);
        }

        Invalidate();
    }

    public void UpdateSnapshot(SensorSnapshot snapshot)
    {
        _snapshot = snapshot;
        if (Visible && !IsDisposed)
        {
            Invalidate();
        }
    }

    /// <summary>Shows the panel at the bottom-right corner of the given screen.</summary>
    public void ShowAt(Screen screen, bool sensorsInfoPage)
    {
        if (IsDisposed)
        {
            return;
        }

        _page = sensorsInfoPage ? PanelPage.SensorsInfo : PanelPage.Main;
        _scale = GetScaleForScreen(screen);

        Size = LogicalSize(_page, _scale);
        UpdateRoundedRegion();
        PositionSavedOrOnScreen(screen);
        _hover = HoverTarget.None;
        _activatedOnce = false;
        Cursor = Cursors.Default;

        if (!Visible)
        {
            Show();
        }

        Invalidate();
        Activate();
        NativeMethods.SetForegroundWindow(Handle);
    }

    public void HidePanel(bool resetPage = true)
    {
        _activatedOnce = false;
        _hover = HoverTarget.None;
        Cursor = Cursors.Default;
        if (Visible)
        {
            Hide();
        }

        if (resetPage)
        {
            _page = PanelPage.Main;
        }
    }

    private static Size LogicalSize(PanelPage page, float scale = 1f) =>
        new(
            (int)Math.Round(LogicalWidth * scale),
            (int)Math.Round((page == PanelPage.SensorsInfo ? InfoHeight : MainHeight) * scale));

    private static float GetScaleForScreen(Screen screen)
    {
        try
        {
            Rectangle wa = screen.WorkingArea;
            NativeMethods.POINT pt = new() { X = wa.Left + wa.Width / 2, Y = wa.Top + wa.Height / 2 };
            IntPtr hmon = NativeMethods.MonitorFromPoint(pt, 2 /* MONITOR_DEFAULTTONEAREST */);
            if (hmon != IntPtr.Zero && NativeMethods.GetDpiForMonitor(hmon, NativeMethods.MDT_EFFECTIVE_DPI, out uint dpiX, out _) == 0 && dpiX > 0)
            {
                return dpiX / 96f;
            }
        }
        catch
        {
            // Older Windows without Shcore: fall back to 100%.
        }

        return 1f;
    }

    private void PositionSavedOrOnScreen(Screen fallbackScreen)
    {
        if (_pinned && _savedLocation is Point saved)
        {
            Screen screen = Screen.FromPoint(saved);
            Rectangle wa = screen.WorkingArea;
            int maxX = Math.Max(wa.Left, wa.Right - Width);
            int maxY = Math.Max(wa.Top, wa.Bottom - Height);
            Location = new Point(
                Math.Clamp(saved.X, wa.Left, maxX),
                Math.Clamp(saved.Y, wa.Top, maxY));
            return;
        }

        PositionOnScreen(fallbackScreen);
    }

    private void PositionOnScreen(Screen screen)
    {
        Rectangle wa = screen.WorkingArea;
        int margin = SP(8);
        int x = wa.Right - Width - margin;
        int y = wa.Bottom - Height - margin;
        if (x < wa.Left + margin)
        {
            x = wa.Left + margin;
        }

        if (y < wa.Top + margin)
        {
            y = wa.Top + margin;
        }

        Location = new Point(x, y);
    }

    private Point ClampToWorkingArea(Point target)
    {
        Screen screen = Screen.FromPoint(new Point(target.X + Math.Min(Width / 2, 24), target.Y + Math.Min(Height / 2, 12)));
        Rectangle wa = screen.WorkingArea;
        int maxX = Math.Max(wa.Left, wa.Right - Width);
        int maxY = Math.Max(wa.Top, wa.Bottom - Height);
        return new Point(
            Math.Clamp(target.X, wa.Left, maxX),
            Math.Clamp(target.Y, wa.Top, maxY));
    }

    private void UpdateRoundedRegion()
    {
        if (!IsHandleCreated || IsDisposed)
        {
            return;
        }

        if (_useDwmCorners)
        {
            // Windows 11 rounds the window itself, including the drop shadow.
            return;
        }

        using GraphicsPath path = GdiHelpers.RoundedRect(new RectangleF(0, 0, Width, Height), 12f * _scale);
        var region = new Region(path);
        Region? old = Region;
        Region = region;
        old?.Dispose();
    }

    private void SwitchPage(PanelPage page)
    {
        if (_page == page)
        {
            return;
        }

        Rectangle oldBounds = Bounds;
        Screen screen = Screen.FromRectangle(oldBounds);
        _page = page;
        _hover = HoverTarget.None;
        Cursor = Cursors.Default;

        Size = LogicalSize(_page, _scale);
        UpdateRoundedRegion();

        if (_pinned && _savedLocation is Point saved)
        {
            // Keep TempPanel anchored at its saved top-left position while switching pages.
            Location = ClampToWorkingArea(saved);
        }
        else
        {
            Rectangle wa = screen.WorkingArea;
            int margin = Math.Max(1, SP(4));
            int x = oldBounds.Right - Width;
            int y = oldBounds.Bottom - Height;
            x = Math.Clamp(x, wa.Left + margin, Math.Max(wa.Left + margin, wa.Right - Width - margin));
            y = Math.Clamp(y, wa.Top + margin, Math.Max(wa.Top + margin, wa.Bottom - Height - margin));
            Location = new Point(x, y);
        }

        Invalidate();
    }

    // ------------------------------------------------------------------ input

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        // Alt+F4 should act like Escape: hide the popup instead of destroying it and leaving dead tray icons.
        if (e.CloseReason == CloseReason.UserClosing)
        {
            e.Cancel = true;
            HidePanel(resetPage: true);
            return;
        }

        base.OnFormClosing(e);
    }

    protected override void OnActivated(EventArgs e)
    {
        base.OnActivated(e);
        _activatedOnce = true;
    }

    protected override void OnDeactivate(EventArgs e)
    {
        base.OnDeactivate(e);
        // TempPanel (pinned) and "Поверх всех окон" (TopMost) must stay visible when another
        // window or the desktop is clicked. Only an unpinned regular popup hides on focus loss.
        if (!_pinned && !TopMost && Visible && _activatedOnce)
        {
            Volatile.Write(ref _lastDeactivateHideTick, Environment.TickCount64);
            HidePanel(resetPage: true);
        }
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.KeyCode == Keys.Escape)
        {
            e.Handled = true;
            if (_page == PanelPage.SensorsInfo)
            {
                SwitchPage(PanelPage.Main);
            }
            else
            {
                HidePanel(resetPage: true);
            }
        }
        else if (e.KeyCode == Keys.Back && _page == PanelPage.SensorsInfo)
        {
            e.Handled = true;
            SwitchPage(PanelPage.Main);
        }
    }

    private HoverTarget HitTest(Point clientPoint)
    {
        var p = new PointF(clientPoint.X / _scale, clientPoint.Y / _scale);
        if (_page == PanelPage.Main)
        {
            if (_rectInfo.Contains(p))
            {
                return HoverTarget.Info;
            }

            if (_rectPin.Contains(p))
            {
                return HoverTarget.Pin;
            }

            if (_rectClose.Contains(p))
            {
                return HoverTarget.Close;
            }

            return HoverTarget.None;
        }

        if (_rectBack.Contains(p))
        {
            return HoverTarget.Back;
        }

        if (_rectClose.Contains(p))
        {
            return HoverTarget.Close;
        }

        if (_rectDone.Contains(p))
        {
            return HoverTarget.Done;
        }

        return HoverTarget.None;
    }

    private void SetHover(HoverTarget target)
    {
        if (_hover == target)
        {
            return;
        }

        _hover = target;
        Cursor = target == HoverTarget.None ? Cursors.Default : Cursors.Hand;
        Invalidate();
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        _suppressClick = false;
        if (e.Button == MouseButtons.Left && HitTest(e.Location) == HoverTarget.None)
        {
            // Drag the panel by its background/header. Works for TempPanel,
            // and also lets the user position the panel before pinning it.
            _dragging = true;
            _dragMoved = false;
            _dragStartCursor = Cursor.Position;
            _dragStartLocation = Location;
            Capture = true;
        }
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (_dragging)
        {
            Point current = Cursor.Position;
            int dx = current.X - _dragStartCursor.X;
            int dy = current.Y - _dragStartCursor.Y;
            if (dx != 0 || dy != 0)
            {
                _dragMoved = true;
                Location = ClampToWorkingArea(new Point(_dragStartLocation.X + dx, _dragStartLocation.Y + dy));
            }

            return;
        }

        SetHover(HitTest(e.Location));
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        base.OnMouseUp(e);
        if (!_dragging || e.Button != MouseButtons.Left)
        {
            return;
        }

        _dragging = false;
        Capture = false;
        if (_dragMoved)
        {
            _suppressClick = true;
            _hover = HoverTarget.None;
            Cursor = Cursors.Default;
            if (_pinned && _page == PanelPage.Main)
            {
                _savedLocation = Location;
                LocationCommitted?.Invoke(Location);
            }
        }
    }

    protected override void OnMouseLeave(EventArgs e)
    {
        base.OnMouseLeave(e);
        if (!_dragging)
        {
            SetHover(HoverTarget.None);
        }
    }

    protected override void OnMouseClick(MouseEventArgs e)
    {
        base.OnMouseClick(e);
        if (_suppressClick)
        {
            _suppressClick = false;
            return;
        }

        if (e.Button != MouseButtons.Left)
        {
            return;
        }

        switch (HitTest(e.Location))
        {
            case HoverTarget.Info:
                SwitchPage(PanelPage.SensorsInfo);
                break;
            case HoverTarget.Pin:
                Pinned = !Pinned;
                break;
            case HoverTarget.Close:
                if (_pinned)
                {
                    Pinned = false;
                }

                HidePanel(resetPage: true);
                break;
            case HoverTarget.Back:
            case HoverTarget.Done:
                SwitchPage(PanelPage.Main);
                break;
        }
    }

    // ------------------------------------------------------------------ painting

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        PaintAll(e.Graphics, _scale, ClientSize.Width, ClientSize.Height);
    }

    private float S(float logical) => logical * _paintScale;
    private int SP(float logical) => (int)Math.Round(logical * _paintScale);
    private RectangleF SR(float x, float y, float w, float h) => new(x * _paintScale, y * _paintScale, w * _paintScale, h * _paintScale);

    private void DrawText(Graphics g, string text, Font font, float x, float y, float w, float h, Color color, TextFormatFlags flags)
    {
        var rect = new Rectangle(SP(x), SP(y), Math.Max(1, SP(w)), Math.Max(1, SP(h)));
        TextRenderer.DrawText(g, text, font, rect, color, flags | TextFormatFlags.NoPrefix | TextFormatFlags.NoPadding);
    }

    private void PaintAll(Graphics g, float scale, int width, int height)
    {
        float previousScale = _paintScale;
        _paintScale = scale;
        try
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;
            g.InterpolationMode = InterpolationMode.HighQualityBicubic;
            g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;

            var full = new RectangleF(0, 0, width, height);
            float radius = S(12f);
            using (GraphicsPath path = GdiHelpers.RoundedRect(full, radius))
            using (var bgBrush = new SolidBrush(Theme.Bg))
            {
                g.FillPath(bgBrush, path);
            }

            if (_page == PanelPage.SensorsInfo)
            {
                PaintInfoPage(g, width, height);
            }
            else
            {
                PaintMainPage(g, width, height);
            }

            // Outer hairline border
            var borderRect = new RectangleF(S(0.5f), S(0.5f), width - S(1f), height - S(1f));
            using (GraphicsPath borderPath = GdiHelpers.RoundedRect(borderRect, Math.Max(1f, radius - S(0.5f))))
            using (var borderPen = new Pen(Theme.BgBorder, Math.Max(1f, S(1f))))
            {
                g.DrawPath(borderPen, borderPath);
            }
        }
        finally
        {
            _paintScale = previousScale;
        }
    }

    private void PaintMainPage(Graphics g, int width, int height)
    {
        const TextFormatFlags leftCenter = TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis;
        const TextFormatFlags center = TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine;

        // Header
        DrawText(g, Loc.L("Мониторинг", "Monitoring"), _fontHeader, 12, 2, 180, 24, Theme.TextPrimary, leftCenter);
        DrawHeaderButtonBackgrounds(g);

        // Info button (opens the "About sensors" page)
        Color infoColor = _hover == HoverTarget.Info ? Theme.TextPrimary : Theme.TextSecondary;
        DrawText(g, "\uE946", _fontGlyph, _rectInfo.X, _rectInfo.Y, _rectInfo.Width, _rectInfo.Height, infoColor, center);

        // Pin button
        Color pinColor = _pinned ? Theme.AccentCpu : (_hover == HoverTarget.Pin ? Theme.TextPrimary : Theme.TextSecondary);
        DrawText(g, "\uE718", _fontGlyph, _rectPin.X, _rectPin.Y, _rectPin.Width, _rectPin.Height, pinColor, center);

        // Close button
        Color closeColor = _hover == HoverTarget.Close ? Theme.TextPrimary : Theme.TextSecondary;
        DrawCloseIcon(g, _rectClose, closeColor);

        // Cards. Under each load bar there is a second, label-less bar:
        // CPU card -> system RAM (green), GPU card -> dedicated video memory (orange).
        DrawCard(
            g,
            y: CardTop,
            title: Loc.L("Процессор", "Processor"),
            device: _snapshot.CpuName,
            accent: Theme.AccentCpu,
            tempC: _snapshot.CpuTempC,
            loadPercent: _snapshot.CpuLoadPercent,
            memoryPercent: _snapshot.MemoryLoadPercent,
            memoryAccent: Theme.AccentMemory,
            loadIcon: BarIconKind.CpuCore,
            memoryIcon: BarIconKind.SystemMemory,
            fanRpm: null);

        DrawCard(
            g,
            y: CardTop + CardHeight + CardGap,
            title: Loc.L("Видеокарта", "Graphics card"),
            device: _snapshot.GpuName,
            accent: Theme.AccentGpu,
            tempC: _snapshot.GpuTempC,
            loadPercent: _snapshot.GpuLoadPercent,
            memoryPercent: _snapshot.VramLoadPercent,
            memoryAccent: Theme.AccentVram,
            loadIcon: BarIconKind.GpuCore,
            memoryIcon: BarIconKind.VideoMemory,
            fanRpm: _snapshot.GpuFanRpm);
    }

    private void DrawHeaderButtonBackgrounds(Graphics g)
    {
        if (_hover == HoverTarget.Info)
        {
            GdiHelpers.FillRounded(g, SR(_rectInfo.X, _rectInfo.Y, _rectInfo.Width, _rectInfo.Height), S(7f), Theme.ButtonHover);
        }

        if (_hover == HoverTarget.Pin)
        {
            GdiHelpers.FillRounded(g, SR(_rectPin.X, _rectPin.Y, _rectPin.Width, _rectPin.Height), S(7f), Theme.ButtonHover);
        }

        if (_hover == HoverTarget.Close)
        {
            GdiHelpers.FillRounded(g, SR(_rectClose.X, _rectClose.Y, _rectClose.Width, _rectClose.Height), S(7f), Theme.ButtonHover);
        }
    }

    private void DrawCloseIcon(Graphics g, RectangleF button, Color color)
    {
        float cx = button.X + button.Width / 2f;
        float cy = button.Y + button.Height / 2f;
        const float d = 3.9f;
        using var pen = new Pen(color, Math.Max(1.3f, S(1.55f)))
        {
            StartCap = LineCap.Round,
            EndCap = LineCap.Round,
        };
        g.DrawLine(pen, S(cx - d), S(cy - d), S(cx + d), S(cy + d));
        g.DrawLine(pen, S(cx + d), S(cy - d), S(cx - d), S(cy + d));
    }

    private void DrawCard(
        Graphics g,
        float y,
        string title,
        string device,
        Color accent,
        double? tempC,
        double? loadPercent,
        double? memoryPercent,
        Color memoryAccent,
        BarIconKind loadIcon,
        BarIconKind memoryIcon,
        int? fanRpm)
    {
        float x = CardLeft;
        float w = CardWidth;
        var card = SR(x, y, w, CardHeight);
        GdiHelpers.FillRounded(g, card, S(10f), Theme.CardBg);
        GdiHelpers.DrawRounded(g, SR(x + 0.5f, y + 0.5f, w - 1f, CardHeight - 1f), S(10f), Theme.CardBorder, Math.Max(1f, S(1f)));

        float innerX = x + CardPadX;
        float innerRight = x + w - CardPadX;
        float innerW = innerRight - innerX;

        const TextFormatFlags leftCenter = TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis;

        // Accent dot + title
        using (var dotBrush = new SolidBrush(accent))
        {
            g.FillEllipse(dotBrush, S(innerX + 0.3f), S(y + 9.25f), S(6f), S(6f));
        }

        DrawText(g, title, _fontCardTitle, innerX + 12, y + 4.5f, innerW - 12 - 72, 15.5f, Theme.TextPrimary, leftCenter);

        // GPU only: fan speed chip right after the card title, e.g. "вент. 1368 об/мин".
        DrawFanChip(g, title, innerX, innerRight, y, fanRpm);

        // Device name — reserve 72 px on the right for the temperature block.
        DrawText(g, device, _fontDevice, innerX, y + 19.5f, innerW - 72, 13.5f, Theme.TextSecondary, leftCenter);

        // Temperature block, right aligned
        DrawTemperature(g, innerRight, y + 0.5f, tempC);

        // Row 1: load (icon + bar + %), colored by the component accent; turns red at very high load.
        // Row 2: memory (icon + bar + %): system RAM under CPU, dedicated VRAM under GPU.
        float barW = innerW - BarIconSize - BarIconGap - StatTextWidth - StatBarGap;
        DrawStatRow(g, innerX, innerRight, barW, barY: y + 39.75f, textY: y + 34f, loadPercent, accent, isLoad: true, loadIcon);
        DrawStatRow(g, innerX, innerRight, barW, barY: y + 54.75f, textY: y + 49f, memoryPercent, memoryAccent, isLoad: false, memoryIcon);
    }

    /// <summary>
    /// Small pill placed right after the card title (GPU card only): "1368 об/мин" or "нет вращения"
    /// for a valid zero reading. Width is measured from the fonts so the chip never reaches the temperature block.
    /// </summary>
    private void DrawFanChip(Graphics g, string title, float innerX, float innerRight, float cardY, int? fanRpm)
    {
        if (fanRpm is null || fanRpm.Value < 0)
        {
            return;
        }

        const TextFormatFlags tight = TextFormatFlags.NoPadding | TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix;
        const float chipHeight = 15f;
        const float padX = 6f;
        const float titleGap = 7f;
        const float tempReserve = 60f;

        float titleWidth = TextRenderer.MeasureText(g, title, _fontCardTitle, new Size(2000, 200), tight).Width / _paintScale;
        string text = fanRpm.Value == 0
            ? Loc.L("нет вращения", "no rotation")
            : $"{fanRpm.Value} {Loc.L("об/мин", "rpm")}";
        float textWidth = TextRenderer.MeasureText(g, text, _fontFan, new Size(2000, 200), tight).Width / _paintScale;
        float chipX = innerX + 12f + titleWidth + titleGap;
        float chipWidth = textWidth + padX * 2f;
        if (chipX + chipWidth > innerRight - tempReserve)
        {
            return;
        }

        float chipY = cardY + 4.75f;
        GdiHelpers.FillRounded(g, SR(chipX, chipY, chipWidth, chipHeight), S(chipHeight / 2f), FanChipBg);

        const TextFormatFlags leftCenter = TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis;
        DrawText(g, text, _fontFan, chipX + padX, chipY, chipWidth - padX * 2f, chipHeight, FanChipText, leftCenter);
    }

    private void DrawStatRow(
        Graphics g,
        float innerX,
        float innerRight,
        float barW,
        float barY,
        float textY,
        double? percent,
        Color fillAccent,
        bool isLoad,
        BarIconKind iconKind)
    {
        const TextFormatFlags rightCenter = TextFormatFlags.Right | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis;

        float barX = innerX + BarIconSize + BarIconGap;
        DrawBarIcon(g, innerX, barY + StatBarHeight / 2f - BarIconSize / 2f, BarIconSize, iconKind, fillAccent);

        GdiHelpers.FillRounded(g, SR(barX, barY, barW, StatBarHeight), S(StatBarHeight / 2f), Theme.Track);

        bool available = percent is not null && double.IsFinite(percent.Value);
        if (available)
        {
            double clamped = Math.Clamp(percent!.Value, 0.0, 100.0);
            if (clamped >= 0.3)
            {
                float fillW = Math.Clamp((float)(barW * clamped / 100.0), StatBarHeight, barW);
                Color fillColor = isLoad ? Theme.LoadFillColor(clamped, fillAccent) : fillAccent;
                GdiHelpers.FillRounded(g, SR(barX, barY, fillW, StatBarHeight), S(StatBarHeight / 2f), fillColor);
            }
        }

        string text = available
            ? $"{(int)Math.Round(Math.Clamp(percent!.Value, 0.0, 100.0), MidpointRounding.AwayFromZero)}%"
            : "…";
        Color textColor = available ? Theme.TextPrimary : Theme.TextMuted;
        DrawText(g, text, _fontLoadValue, innerRight - StatTextWidth, textY, StatTextWidth, 16f, textColor, rightCenter);
    }

    /// <summary>
    /// Draws one of the four small bar icons in a 12x12 logical box, scaled with the panel DPI:
    /// CPU chip, graphics card, RAM module or VRAM chip.
    /// </summary>
    private void DrawBarIcon(Graphics g, float x, float y, float size, BarIconKind kind, Color color)
    {
        if (size <= 0f)
        {
            return;
        }

        GraphicsState state = g.Save();
        try
        {
            g.TranslateTransform(S(x), S(y));
            float scale = _paintScale * (size / 12f);
            if (scale <= 0.001f)
            {
                return;
            }

            g.ScaleTransform(scale, scale);

            const float stroke = 1.1f;
            using var pen = new Pen(color, stroke)
            {
                StartCap = LineCap.Round,
                EndCap = LineCap.Round,
                LineJoin = LineJoin.Round,
            };
            using var softPen = new Pen(Color.FromArgb(155, color), stroke * 0.85f)
            {
                StartCap = LineCap.Round,
                EndCap = LineCap.Round,
                LineJoin = LineJoin.Round,
            };
            using var tintBrush = new SolidBrush(Color.FromArgb(54, color));
            using var accentBrush = new SolidBrush(Color.FromArgb(215, color));
            using var detailBrush = new SolidBrush(Color.FromArgb(175, color));

            switch (kind)
            {
                case BarIconKind.CpuCore:
                    DrawCpuCoreIcon(g, color, stroke, tintBrush, accentBrush, detailBrush);
                    break;
                case BarIconKind.GpuCore:
                    DrawGpuCoreIcon(g, color, stroke, pen, softPen, tintBrush, accentBrush, detailBrush);
                    break;
                case BarIconKind.SystemMemory:
                    DrawRamIcon(g, color, stroke, tintBrush, accentBrush, detailBrush);
                    break;
                case BarIconKind.VideoMemory:
                    DrawVramIcon(g, color, stroke, tintBrush, accentBrush, detailBrush);
                    break;
            }
        }
        finally
        {
            g.Restore(state);
        }
    }

    private static void DrawCpuCoreIcon(
        Graphics g,
        Color color,
        float stroke,
        Brush tintBrush,
        Brush accentBrush,
        Brush detailBrush)
    {
        // Pins on all four sides, then the chip body and central die.
        foreach (float p in new[] { 3.8f, 7.2f })
        {
            g.FillRectangle(detailBrush, p, 0.7f, 1.0f, 2.4f);
            g.FillRectangle(detailBrush, p, 8.9f, 1.0f, 2.4f);
            g.FillRectangle(detailBrush, 0.7f, p, 2.4f, 1.0f);
            g.FillRectangle(detailBrush, 8.9f, p, 2.4f, 1.0f);
        }

        var body = new RectangleF(2.4f, 2.4f, 7.2f, 7.2f);
        GdiHelpers.FillRounded(g, body, 1.5f, tintBrush);
        GdiHelpers.DrawRounded(g, body, 1.5f, color, stroke);
        GdiHelpers.FillRounded(g, new RectangleF(4.75f, 4.75f, 2.5f, 2.5f), 0.65f, accentBrush);
    }

    private static void DrawGpuCoreIcon(
        Graphics g,
        Color color,
        float stroke,
        Pen pen,
        Pen softPen,
        Brush tintBrush,
        Brush accentBrush,
        Brush detailBrush)
    {
        // Bracket, card body, cooling fan and edge connector.
        g.DrawLine(pen, 1.25f, 1.8f, 1.25f, 10.2f);
        g.DrawLine(pen, 1.25f, 10.2f, 2.4f, 10.2f);

        foreach (float p in new[] { 4.2f, 5.5f, 6.8f })
        {
            g.FillRectangle(detailBrush, p, 8.75f, 0.8f, 0.95f);
        }

        var body = new RectangleF(1.9f, 3.0f, 9.0f, 5.8f);
        GdiHelpers.FillRounded(g, body, 1.45f, tintBrush);
        GdiHelpers.DrawRounded(g, body, 1.45f, color, stroke);

        g.DrawLine(softPen, 3.0f, 4.65f, 4.45f, 4.65f);
        g.DrawLine(softPen, 3.0f, 6.05f, 4.45f, 6.05f);

        const float cx = 7.35f;
        const float cy = 5.9f;
        const float radius = 2.0f;
        g.DrawEllipse(pen, cx - radius, cy - radius, radius * 2f, radius * 2f);
        g.FillEllipse(accentBrush, cx - 0.65f, cy - 0.65f, 1.3f, 1.3f);
    }

    private static void DrawRamIcon(
        Graphics g,
        Color color,
        float stroke,
        Brush tintBrush,
        Brush accentBrush,
        Brush detailBrush)
    {
        // Golden-finger pins, DIMM board, four memory chips and the bottom key notch.
        foreach (float x in new[] { 1.8f, 3.1f, 4.4f, 7.6f, 8.9f, 10.2f })
        {
            g.FillRectangle(detailBrush, x, 8.65f, 0.8f, 1.45f);
        }

        var body = new RectangleF(1.0f, 3.3f, 10.0f, 5.5f);
        GdiHelpers.FillRounded(g, body, 1.2f, tintBrush);
        GdiHelpers.DrawRounded(g, body, 1.2f, color, stroke);

        foreach (float x in new[] { 2.0f, 4.1f, 6.2f, 8.3f })
        {
            GdiHelpers.FillRounded(g, new RectangleF(x, 4.4f, 1.7f, 2.6f), 0.35f, accentBrush);
        }

        using (var notchBrush = new SolidBrush(Theme.CardBg))
        {
            GdiHelpers.FillRounded(g, new RectangleF(5.35f, 7.65f, 1.3f, 1.45f), 0.25f, notchBrush);
        }
    }

    private static void DrawVramIcon(
        Graphics g,
        Color color,
        float stroke,
        Brush tintBrush,
        Brush accentBrush,
        Brush detailBrush)
    {
        // Memory chip with side pins and a 2x2 array of memory cells.
        foreach (float y in new[] { 3.9f, 5.5f, 7.1f })
        {
            g.FillRectangle(detailBrush, 0.8f, y, 1.8f, 1.0f);
            g.FillRectangle(detailBrush, 9.4f, y, 1.8f, 1.0f);
        }

        var body = new RectangleF(2.1f, 2.4f, 7.8f, 7.2f);
        GdiHelpers.FillRounded(g, body, 1.45f, tintBrush);
        GdiHelpers.DrawRounded(g, body, 1.45f, color, stroke);

        foreach (float y in new[] { 4.0f, 6.25f })
        {
            foreach (float x in new[] { 3.35f, 6.45f })
            {
                GdiHelpers.FillRounded(g, new RectangleF(x, y, 2.2f, 1.75f), 0.4f, accentBrush);
            }
        }
    }

    private void DrawTemperature(Graphics g, float innerRight, float cardTop, double? tempC)
    {
        bool available = tempC is not null && double.IsFinite(tempC.Value);
        string valueText = available
            ? ((int)Math.Round(tempC!.Value, MidpointRounding.AwayFromZero)).ToString(CultureInfo.InvariantCulture)
            : "—";
        string unitText = available ? "°C" : Loc.L("н/д", "n/a");

        Color valueColor = available ? Theme.TempColor(tempC) : Theme.TextDash;
        Color unitColor = available
            ? (tempC!.Value >= Theme.TempWarnC ? valueColor : Theme.TextSecondary)
            : Theme.TextMuted;

        const TextFormatFlags tight = TextFormatFlags.NoPadding | TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix;
        Size valueSize = TextRenderer.MeasureText(g, valueText, _fontTemp, new Size(1000, 1000), tight);
        Size unitSize = TextRenderer.MeasureText(g, unitText, _fontTempUnit, new Size(1000, 1000), tight);

        int right = SP(innerRight);
        int gap = SP(1.5f);
        int valueX = right - unitSize.Width - gap - valueSize.Width;
        int valueY = SP(cardTop);
        int unitX = right - unitSize.Width;
        // Sit the unit near the baseline of the big digits.
        int unitY = valueY + (int)((valueSize.Height - unitSize.Height) * 0.64f);

        TextRenderer.DrawText(g, valueText, _fontTemp, new Point(valueX, valueY), valueColor, tight);
        TextRenderer.DrawText(g, unitText, _fontTempUnit, new Point(unitX, unitY), unitColor, tight);
    }

    // ------------------------------------------------------------------ info page

    private void PaintInfoPage(Graphics g, int width, int height)
    {
        const TextFormatFlags leftCenter = TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis;
        const TextFormatFlags leftTop = TextFormatFlags.Left | TextFormatFlags.Top | TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis;
        const TextFormatFlags center = TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine;

        // Header: back button, title, close button
        if (_hover == HoverTarget.Back)
        {
            GdiHelpers.FillRounded(g, SR(_rectBack.X, _rectBack.Y, _rectBack.Width, _rectBack.Height), S(7f), Theme.ButtonHover);
        }

        DrawBackIcon(g, _rectBack, _hover == HoverTarget.Back ? Theme.TextPrimary : Theme.TextSecondary);
        DrawText(g, Loc.L("О датчиках", "About sensors"), _fontHeader, 36, 2, 200, 24, Theme.TextPrimary, leftCenter);

        if (_hover == HoverTarget.Close)
        {
            GdiHelpers.FillRounded(g, SR(_rectClose.X, _rectClose.Y, _rectClose.Width, _rectClose.Height), S(7f), Theme.ButtonHover);
        }

        DrawCloseIcon(g, _rectClose, _hover == HoverTarget.Close ? Theme.TextPrimary : Theme.TextSecondary);

        DrawText(g, Loc.L("Температура ЦП — только через PawnIO", "CPU temperature — PawnIO only"), _fontInfoSubtitle, 12, 28, 256, 15, Theme.TextMuted, leftCenter);

        // Sources
        DrawText(g, Loc.L("Источники данных", "Data sources"), _fontSection, 12, 47, 200, 14, Theme.TextSecondary, leftCenter);

        (string Text, Color Dot)[] sources =
        {
            (Loc.L("Загрузка ЦП — системный таймер Windows", "CPU load — Windows system timer"), Theme.AccentCpu),
            (Loc.L("Загрузка ГП — счётчик GPU Engine (PDH)", "GPU load — GPU Engine counter (PDH)"), Theme.AccentGpu),
            (Loc.L("Температура ГП — D3DKMT (драйвер)", "GPU temperature — D3DKMT (driver)"), Theme.AccentGpu),
            (Loc.L("Температура ЦП — PawnIO (Intel MSR, AMD SMN)", "CPU temperature — PawnIO (Intel MSR, AMD SMN)"), Theme.AccentCpu),
        };

        float rowY = 63f;
        const float rowStep = 15.5f;
        foreach ((string text, Color dot) in sources)
        {
            using (var dotBrush = new SolidBrush(dot))
            {
                g.FillEllipse(dotBrush, S(14f), S(rowY + 5.75f), S(4f), S(4f));
            }

            DrawText(g, text, _fontSource, 22, rowY, LogicalWidth - 32, 15.5f, Theme.TextSecondary, leftCenter);
            rowY += rowStep;
        }

        // Callout
        var callout = SR(8, 134, LogicalWidth - 16, 90);
        GdiHelpers.FillRounded(g, callout, S(10f), Theme.CalloutBg);
        GdiHelpers.DrawRounded(g, SR(8.5f, 134.5f, LogicalWidth - 17, 89), S(10f), Theme.CalloutBorder, Math.Max(1f, S(1f)));

        using (var badgeBrush = new SolidBrush(CalloutIconBg))
        using (var badgePen = new Pen(CalloutIconBorder, Math.Max(1f, S(1f))))
        {
            var badge = SR(20, 143, 16, 16);
            g.FillEllipse(badgeBrush, badge);
            g.DrawEllipse(badgePen, badge);
        }

        DrawText(g, "!", _fontCalloutTitle, 20, 142.5f, 16, 17, Theme.Warn, center);
        DrawText(g, Loc.L("Про температуру ЦП", "CPU temperature"), _fontCalloutTitle, 42, 141, 220, 19, Theme.TextPrimary, leftCenter);

        string[] bodyLines =
        {
            Loc.L("Температуру ЦП отдаёт драйвер (MSR/SMN).", "CPU temperature is provided by a kernel"),
            Loc.L("TrayMonitor читает её через PawnIO и сам", "driver via PawnIO (MSR/SMN). TrayMonitor"),
            Loc.L("ничего не ставит. Без PawnIO будет «—».", "installs nothing. Without PawnIO: «—»."),
        };
        float bodyY = 163f;
        foreach (string line in bodyLines)
        {
            DrawText(g, line, _fontCalloutBody, 20, bodyY, 240, 15, Theme.TextSecondary, leftTop);
            bodyY += 15.2f;
        }

        // Current state
        DrawText(g, Loc.L("Сейчас", "Now"), _fontSection, 12, 230, 200, 14, Theme.TextSecondary, leftCenter);

        bool hasSnapshot = _snapshot.Timestamp != DateTime.MinValue;
        string cpuLoad = FormatLoad(_snapshot.CpuLoadPercent);
        string gpuLoad = FormatLoad(_snapshot.GpuLoadPercent);
        string cpuTemp = FormatTempStatus(_snapshot.CpuTempC, hasSnapshot);
        string gpuTemp = FormatTempStatus(_snapshot.GpuTempC, hasSnapshot);
        string cpuSource = _snapshot.CpuTempC is not null
            ? (_snapshot.CpuTempSource ?? "—")
            : (hasSnapshot
                ? Loc.L("PawnIO недоступен", "PawnIO unavailable")
                : Loc.L("проверка…", "checking…"));
        string gpuSource;
        if (_snapshot.GpuTempC is not null)
        {
            gpuSource = _snapshot.GpuTempSource ?? "D3DKMT";
            if (_snapshot.GpuFanRpm is int rpm)
            {
                gpuSource += rpm <= 0
                    ? Loc.L(" · нет вращения", " · no rotation")
                    : $" · {rpm} {Loc.L("об/мин", "rpm")}";
            }
        }
        else
        {
            gpuSource = hasSnapshot
                ? Loc.L("датчик не найден", "sensor not found")
                : Loc.L("проверка…", "checking…");
        }

        const float labelX = 12f;
        const float labelW = 31f;
        const float loadX = 44f;
        const float tempX = 84f;
        const float sourceX = 143f;
        const float sourceW = LogicalWidth - 12f - sourceX;

        DrawText(g, Loc.L("ЦП", "CPU"), _fontStatusLabel, labelX, 245, labelW, 15, Theme.AccentCpu, leftCenter);
        DrawText(g, cpuLoad, _fontStatusValue, loadX, 245, 38, 15, Theme.TextPrimary, leftCenter);
        DrawText(g, cpuTemp, _fontStatusValue, tempX, 245, 54, 15, Theme.TempColor(_snapshot.CpuTempC), leftCenter);
        DrawText(g, cpuSource, _fontStatusSource, sourceX, 245, sourceW, 15, Theme.TextMuted, leftCenter);

        DrawText(g, Loc.L("ГП", "GPU"), _fontStatusLabel, labelX, 261, labelW, 15, Theme.AccentGpu, leftCenter);
        DrawText(g, gpuLoad, _fontStatusValue, loadX, 261, 38, 15, Theme.TextPrimary, leftCenter);
        DrawText(g, gpuTemp, _fontStatusValue, tempX, 261, 54, 15, Theme.TempColor(_snapshot.GpuTempC), leftCenter);
        DrawText(g, gpuSource, _fontStatusSource, sourceX, 261, sourceW, 15, Theme.TextMuted, leftCenter);

        DrawText(g, _snapshot.GpuName, _fontStatusSource, loadX, 277, LogicalWidth - 12 - loadX, 14, Theme.TextMuted, leftCenter);

        // "Понятно" button
        Color buttonColor = _hover == HoverTarget.Done ? Theme.PrimaryButtonHover : Theme.PrimaryButton;
        GdiHelpers.FillRounded(g, SR(_rectDone.X, _rectDone.Y, _rectDone.Width, _rectDone.Height), S(8f), buttonColor);
        DrawText(g, Loc.L("Понятно", "Got it"), _fontButton, _rectDone.X, _rectDone.Y, _rectDone.Width, _rectDone.Height, Color.White, center);
    }

    private static string FormatLoad(double? load)
    {
        if (load is null || !double.IsFinite(load.Value))
        {
            return "…";
        }

        return $"{(int)Math.Round(Math.Clamp(load.Value, 0.0, 100.0), MidpointRounding.AwayFromZero)}%";
    }

    private static string FormatTempStatus(double? tempC, bool hasSnapshot)
    {
        if (tempC is not null && double.IsFinite(tempC.Value))
        {
            return $"{(int)Math.Round(tempC.Value, MidpointRounding.AwayFromZero)} °C";
        }

        return hasSnapshot ? Loc.L("н/д", "n/a") : "…";
    }

    private void DrawBackIcon(Graphics g, RectangleF button, Color color)
    {
        float cx = button.X + button.Width / 2f;
        float cy = button.Y + button.Height / 2f;
        using var pen = new Pen(color, Math.Max(1.3f, S(1.55f)))
        {
            StartCap = LineCap.Round,
            EndCap = LineCap.Round,
            LineJoin = LineJoin.Round,
        };
        g.DrawLines(pen, new[]
        {
            new PointF(S(cx + 2.2f), S(cy - 4.2f)),
            new PointF(S(cx - 2.2f), S(cy)),
            new PointF(S(cx + 2.2f), S(cy + 4.2f)),
        });
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _fontHeader.Dispose();
            _fontCardTitle.Dispose();
            _fontDevice.Dispose();
            _fontFan.Dispose();
            _fontTemp.Dispose();
            _fontTempUnit.Dispose();
            _fontLoadValue.Dispose();
            _fontInfoSubtitle.Dispose();
            _fontSection.Dispose();
            _fontSource.Dispose();
            _fontCalloutTitle.Dispose();
            _fontCalloutBody.Dispose();
            _fontStatusLabel.Dispose();
            _fontStatusValue.Dispose();
            _fontStatusSource.Dispose();
            _fontButton.Dispose();
            _fontGlyph.Dispose();
        }

        base.Dispose(disposing);
    }
}
