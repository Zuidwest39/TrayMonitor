using System.Drawing;
using System.Windows.Forms;
using TrayMonitor.Notifications;
using TrayMonitor.Sensors;
using TrayMonitor.UI;

namespace TrayMonitor;

/// <summary>Owns the tray icon(s), context menu, popup panel and sampling loop.</summary>
internal sealed class TrayApplicationContext : ApplicationContext
{
    /// <summary>One tray icon with its cached bitmap and tooltip.</summary>
    private sealed class TraySlot : IDisposable
    {
        public NotifyIcon Notify { get; }
        public Icon? Icon { get; set; }
        public string IconKey { get; set; } = string.Empty;
        public string Tooltip { get; set; } = string.Empty;

        public TraySlot(ContextMenuStrip menu)
        {
            Notify = new NotifyIcon
            {
                ContextMenuStrip = menu,
                Text = "TrayMonitor",
                Visible = false,
            };
        }

        public void Dispose()
        {
            try
            {
                Notify.Visible = false;
                Notify.Dispose();
            }
            catch
            {
                // ignore
            }

            Icon?.Dispose();
            Icon = null;
        }
    }

    private readonly AppSettings _settings;
    private readonly SensorService _sensors;
    private readonly FanAlertService _fanAlert = new();
    private readonly MonitorPanel _panel;
    private readonly ContextMenuStrip _menu;
    private readonly Font _menuFont;
    private readonly System.Windows.Forms.Timer _pollTimer;
    private readonly System.Windows.Forms.Timer _startupTimer;
    private readonly EventWaitHandle _showEvent;
    private readonly EventWaitHandle _exitRequestEvent;
    private readonly EventWaitHandle _stopListenerEvent = new(false, EventResetMode.ManualReset);
    private readonly Thread _showListener;
    private readonly bool _startedByAutostart;

    private readonly ToolStripMenuItem _miOpen;
    private readonly ToolStripMenuItem _traySubmenu;
    private readonly ToolStripMenuItem _miTrayBoth;
    private readonly ToolStripMenuItem _miTrayMax;
    private readonly ToolStripMenuItem _miTrayCpuTemp;
    private readonly ToolStripMenuItem _miTrayGpuTemp;
    private readonly ToolStripMenuItem _miTrayCpuLoad;
    private readonly ToolStripMenuItem _miTrayGpuLoad;
    private readonly ToolStripMenuItem _intervalSubmenu;
    private readonly ToolStripMenuItem _miInterval1;
    private readonly ToolStripMenuItem _miInterval2;
    private readonly ToolStripMenuItem _miInterval5;
    private readonly ToolStripMenuItem _miPin;
    private readonly ToolStripMenuItem _miTopMost;
    private readonly ToolStripMenuItem _opacitySubmenu;
    private readonly ToolStripMenuItem _miOpacity100;
    private readonly ToolStripMenuItem _miOpacity90;
    private readonly ToolStripMenuItem _miOpacity80;
    private readonly ToolStripMenuItem _miOpacity70;
    private readonly ToolStripMenuItem _miOpacity60;
    private readonly ToolStripMenuItem _miOpacity50;
    private readonly ToolStripMenuItem _miFanAlertEnabled;
    private readonly ToolStripMenuItem _miFanAlertSettings;
    private readonly ToolStripMenuItem _miAutostart;
    private readonly ToolStripMenuItem _languageSubmenu;
    private readonly ToolStripMenuItem _miLanguageSystem;
    private readonly ToolStripMenuItem _miLanguageRussian;
    private readonly ToolStripMenuItem _miLanguageEnglish;
    private readonly ToolStripMenuItem _miAbout;
    private readonly ToolStripMenuItem _miExit;

    private readonly TraySlot _cpuSlot;
    private readonly TraySlot _gpuSlot;

    private SensorSnapshot? _lastSnapshot;
    private bool _disposed;

    public TrayApplicationContext(EventWaitHandle showEvent, EventWaitHandle exitRequestEvent, bool startedByAutostart)
    {
        _showEvent = showEvent;
        _exitRequestEvent = exitRequestEvent;
        _startedByAutostart = startedByAutostart;
        _settings = AppSettings.Load();
        Loc.SetLanguage(_settings.Language);
        _fanAlert.UpdateConfig(FanAlertConfig.FromSettings(_settings));
        Autostart.MigrateRunEntryToTask();
        _sensors = new SensorService(_settings.UpdateIntervalMs);
        Point? savedPanelLocation = _settings.PanelX is int panelX && _settings.PanelY is int panelY
            ? new Point(panelX, panelY)
            : null;
        _panel = new MonitorPanel(
            _sensors.Current,
            _settings.Pinned,
            _settings.PanelOpacityPercent,
            _settings.PanelTopMost,
            savedPanelLocation);
        _panel.PinnedChanged += OnPanelPinnedChanged;
        _panel.LocationCommitted += OnPanelLocationCommitted;
        _ = _panel.Handle; // create the handle now so second-instance notifications can be queued

        ToolStripManager.Renderer = new DarkMenuRenderer();
        _menuFont = new Font("Segoe UI", 9f, FontStyle.Regular, GraphicsUnit.Point);

        // ---- context menu ----
        _menu = new ContextMenuStrip
        {
            Renderer = new DarkMenuRenderer(),
            BackColor = Theme.MenuBg,
            ForeColor = Theme.TextPrimary,
            Font = _menuFont,
            ShowCheckMargin = true,
            ShowImageMargin = false,
            DropShadowEnabled = true,
            Padding = new Padding(2, 4, 2, 4),
        };

        _miOpen = MakeItem(Loc.L("Открыть панель", "Open panel"), (_, _) => QueueShowPanel(infoPage: false));
        _menu.Items.Add(_miOpen);
        _menu.Items.Add(MakeSeparator());

        _miTrayBoth = MakeRadio(Loc.L("Температура ЦП и ГП (два значка)", "CPU & GPU temperature (two icons)"), () => SetTrayMetric(TrayMetric.BothTemperatures));
        _miTrayMax = MakeRadio(Loc.L("Максимальная температура", "Maximum temperature"), () => SetTrayMetric(TrayMetric.MaxTemperature));
        _miTrayCpuTemp = MakeRadio(Loc.L("Температура ЦП", "CPU temperature"), () => SetTrayMetric(TrayMetric.CpuTemperature));
        _miTrayGpuTemp = MakeRadio(Loc.L("Температура ГП", "GPU temperature"), () => SetTrayMetric(TrayMetric.GpuTemperature));
        _miTrayCpuLoad = MakeRadio(Loc.L("Загрузка ЦП", "CPU load"), () => SetTrayMetric(TrayMetric.CpuLoad));
        _miTrayGpuLoad = MakeRadio(Loc.L("Загрузка ГП", "GPU load"), () => SetTrayMetric(TrayMetric.GpuLoad));
        _traySubmenu = MakeSubmenu(
            Loc.L("Значок в трее", "Tray icon"),
            _miTrayBoth,
            _miTrayMax,
            _miTrayCpuTemp,
            _miTrayGpuTemp,
            _miTrayCpuLoad,
            _miTrayGpuLoad);
        _menu.Items.Add(_traySubmenu);

        _miInterval1 = MakeRadio(Loc.L("Каждую секунду", "Every second"), () => SetInterval(1000));
        _miInterval2 = MakeRadio(Loc.L("Каждые 2 секунды", "Every 2 seconds"), () => SetInterval(2000));
        _miInterval5 = MakeRadio(Loc.L("Каждые 5 секунд", "Every 5 seconds"), () => SetInterval(5000));
        _intervalSubmenu = MakeSubmenu(
            Loc.L("Обновление", "Update interval"),
            _miInterval1,
            _miInterval2,
            _miInterval5);
        _menu.Items.Add(_intervalSubmenu);

        _menu.Items.Add(MakeSeparator());

        _miPin = MakeItem("TempPanel", (_, _) => TogglePinFromMenu());
        _menu.Items.Add(_miPin);

        _miTopMost = MakeItem(Loc.L("Поверх всех окон", "Always on top"), (_, _) => ToggleTopMost());
        _menu.Items.Add(_miTopMost);

        _miOpacity100 = MakeRadio("100%", () => SetPanelOpacity(100));
        _miOpacity90 = MakeRadio("90%", () => SetPanelOpacity(90));
        _miOpacity80 = MakeRadio("80%", () => SetPanelOpacity(80));
        _miOpacity70 = MakeRadio("70%", () => SetPanelOpacity(70));
        _miOpacity60 = MakeRadio("60%", () => SetPanelOpacity(60));
        _miOpacity50 = MakeRadio("50%", () => SetPanelOpacity(50));
        _opacitySubmenu = MakeSubmenu(
            Loc.L("Прозрачность", "Opacity"),
            _miOpacity100,
            _miOpacity90,
            _miOpacity80,
            _miOpacity70,
            _miOpacity60,
            _miOpacity50);
        _menu.Items.Add(_opacitySubmenu);

        _miFanAlertEnabled = MakeItem(Loc.L("Оповещать, если вентилятор остановлен", "Alert if the fan stops"), (_, _) => ToggleFanAlert());
        _menu.Items.Add(_miFanAlertEnabled);

        _miFanAlertSettings = MakeItem(Loc.L("Email для оповещения…", "Alert email…"), (_, _) => OpenFanAlertSettings());
        _menu.Items.Add(_miFanAlertSettings);

        _miAutostart = MakeItem(Loc.L("Запускать при входе в Windows", "Start with Windows"), (_, _) => ToggleAutostart());
        _menu.Items.Add(_miAutostart);

        _miLanguageSystem = MakeRadio(Loc.L("Системный (Windows)", "System (Windows)"), () => SetLanguage(AppLanguage.System));
        _miLanguageRussian = MakeRadio("Русский", () => SetLanguage(AppLanguage.Russian));
        _miLanguageEnglish = MakeRadio("English", () => SetLanguage(AppLanguage.English));
        _languageSubmenu = MakeSubmenu(
            Loc.L("Язык", "Language"),
            _miLanguageSystem,
            _miLanguageRussian,
            _miLanguageEnglish);
        _menu.Items.Add(_languageSubmenu);

        _menu.Items.Add(MakeSeparator());

        _miAbout = MakeItem(Loc.L("О датчиках…", "About sensors…"), (_, _) => QueueShowPanel(infoPage: true));
        _menu.Items.Add(_miAbout);
        _miExit = MakeItem(Loc.L("Выход", "Exit"), (_, _) => ExitApplication());
        _menu.Items.Add(_miExit);

        _menu.Opening += (_, _) => SyncMenuChecks();

        // ---- tray icons: CPU (blue) + GPU (violet) in the default mode ----
        _cpuSlot = new TraySlot(_menu);
        _gpuSlot = new TraySlot(_menu);
        _cpuSlot.Notify.MouseUp += OnTrayMouseUp;
        _gpuSlot.Notify.MouseUp += OnTrayMouseUp;

        _sensors.Start();
        UpdateTray(_sensors.Current);

        // ---- polling UI timer ----
        _pollTimer = new System.Windows.Forms.Timer { Interval = 120 };
        _pollTimer.Tick += (_, _) => PollSensors();
        _pollTimer.Start();

        // ---- show panel shortly after the message loop starts ----
        _startupTimer = new System.Windows.Forms.Timer { Interval = 80 };
        _startupTimer.Tick += OnStartupTick;
        _startupTimer.Start();

        // ---- second-instance notifications ----
        _showListener = new Thread(ShowListenerLoop)
        {
            IsBackground = true,
            Name = "TrayMonitor.ShowListener",
        };
        _showListener.Start();
    }

    private ToolStripMenuItem MakeItem(string text, EventHandler? onClick)
    {
        var item = new ToolStripMenuItem(text)
        {
            ForeColor = Theme.TextPrimary,
            Padding = new Padding(2, 4, 2, 4),
        };
        if (onClick is not null)
        {
            item.Click += onClick;
        }

        return item;
    }

    private ToolStripMenuItem MakeRadio(string text, Action action)
    {
        ToolStripMenuItem item = MakeItem(text, (_, _) => action());
        item.Tag = "radio";
        return item;
    }

    private ToolStripMenuItem MakeSubmenu(string text, params ToolStripMenuItem[] children)
    {
        ToolStripMenuItem parent = MakeItem(text, null);
        parent.DropDown.BackColor = Theme.MenuBg;
        parent.DropDown.ForeColor = Theme.TextPrimary;
        parent.DropDown.Font = _menuFont;
        parent.DropDown.Padding = new Padding(2, 4, 2, 4);
        parent.DropDownItems.AddRange(children);
        return parent;
    }

    private ToolStripSeparator MakeSeparator() => new()
    {
        ForeColor = Theme.MenuSeparator,
        BackColor = Theme.MenuBg,
    };

    private void OnStartupTick(object? sender, EventArgs e)
    {
        _startupTimer.Stop();
        _startupTimer.Dispose();

        // Launched manually: show the panel. Started at login: stay in the tray unless it was pinned.
        if (!_startedByAutostart || _settings.Pinned)
        {
            ShowPanel(infoPage: false);
        }
    }

    private void PollSensors()
    {
        SensorSnapshot snapshot = _sensors.Current;
        if (ReferenceEquals(snapshot, _lastSnapshot))
        {
            return;
        }

        _lastSnapshot = snapshot;
        UpdateTray(snapshot);
        _panel.UpdateSnapshot(snapshot);
        _fanAlert.Observe(snapshot);
    }

    private void UpdateTray(SensorSnapshot snapshot)
    {
        if (_disposed)
        {
            return;
        }

        int iconSize = Math.Clamp(SystemInformation.SmallIconSize.Width, 16, 64);

        if (_settings.TrayMetric == TrayMetric.BothTemperatures)
        {
            // Two separate badges: CPU is blue, GPU is violet; digits stay readable at 16x16.
            UpdateSlot(_cpuSlot, TrayBadgeKind.CpuTemperature, snapshot, iconSize, BuildComponentTooltip(snapshot, gpu: false));
            UpdateSlot(_gpuSlot, TrayBadgeKind.GpuTemperature, snapshot, iconSize, BuildComponentTooltip(snapshot, gpu: true));
            if (!_cpuSlot.Notify.Visible)
            {
                _cpuSlot.Notify.Visible = true;
            }

            if (!_gpuSlot.Notify.Visible)
            {
                _gpuSlot.Notify.Visible = true;
            }

            return;
        }

        TrayBadgeKind kind;
        string tooltip;
        switch (_settings.TrayMetric)
        {
            case TrayMetric.CpuTemperature:
                kind = TrayBadgeKind.CpuTemperature;
                tooltip = BuildComponentTooltip(snapshot, gpu: false);
                break;
            case TrayMetric.GpuTemperature:
                kind = TrayBadgeKind.GpuTemperature;
                tooltip = BuildComponentTooltip(snapshot, gpu: true);
                break;
            case TrayMetric.CpuLoad:
                kind = TrayBadgeKind.CpuLoad;
                tooltip = BuildComponentTooltip(snapshot, gpu: false);
                break;
            case TrayMetric.GpuLoad:
                kind = TrayBadgeKind.GpuLoad;
                tooltip = BuildComponentTooltip(snapshot, gpu: true);
                break;
            case TrayMetric.MaxTemperature:
            default:
                kind = TrayBadgeKind.MaxTemperature;
                tooltip = BuildFullTooltip(snapshot);
                break;
        }

        UpdateSlot(_cpuSlot, kind, snapshot, iconSize, tooltip);
        if (!_cpuSlot.Notify.Visible)
        {
            _cpuSlot.Notify.Visible = true;
        }

        if (_gpuSlot.Notify.Visible)
        {
            _gpuSlot.Notify.Visible = false;
        }
    }

    private static void UpdateSlot(TraySlot slot, TrayBadgeKind kind, SensorSnapshot snapshot, int iconSize, string tooltip)
    {
        TrayBadge badge = TrayIconFactory.ResolveBadge(kind, snapshot);
        string key = $"{badge.Text}|{badge.Background.ToArgb()}|{iconSize}";
        if (key != slot.IconKey)
        {
            Icon newIcon = TrayIconFactory.CreateIcon(badge.Text, badge.Background, iconSize);
            Icon? oldIcon = slot.Icon;
            slot.Icon = newIcon;
            slot.IconKey = key;
            slot.Notify.Icon = newIcon;
            oldIcon?.Dispose();
        }

        if (tooltip != slot.Tooltip)
        {
            slot.Tooltip = tooltip;
            slot.Notify.Text = tooltip;
        }
    }

    private static string BuildComponentTooltip(SensorSnapshot snapshot, bool gpu)
    {
        string temp = FormatTemp(gpu ? snapshot.GpuTempC : snapshot.CpuTempC);
        string load = FormatPercent(gpu ? snapshot.GpuLoadPercent : snapshot.CpuLoadPercent);
        string head = gpu
            ? Loc.L("ГП: ", "GPU: ") + temp + " · " + load
            : Loc.L("ЦП: ", "CPU: ") + temp + " · " + load;
        string name = gpu ? snapshot.GpuName : snapshot.CpuName;
        string text = string.IsNullOrWhiteSpace(name) ? head : head + "\n" + name;
        return ClampTooltip(text);
    }

    private static string BuildFullTooltip(SensorSnapshot snapshot)
    {
        string cpuLoad = FormatPercent(snapshot.CpuLoadPercent);
        string gpuLoad = FormatPercent(snapshot.GpuLoadPercent);
        string cpuTemp = FormatTemp(snapshot.CpuTempC);
        string gpuTemp = FormatTemp(snapshot.GpuTempC);

        string text = Loc.L("ЦП: ", "CPU: ") + cpuTemp + " · " + cpuLoad
            + "\n" + Loc.L("ГП: ", "GPU: ") + gpuTemp + " · " + gpuLoad;
        if (!string.IsNullOrWhiteSpace(snapshot.GpuName))
        {
            text += "\n" + snapshot.GpuName;
        }

        return ClampTooltip(text);
    }

    private static string ClampTooltip(string text) =>
        text.Length > 120 ? text[..119] + "…" : text;

    private static string FormatPercent(double? value) =>
        value is null || !double.IsFinite(value.Value)
            ? "…"
            : $"{(int)Math.Round(Math.Clamp(value.Value, 0.0, 100.0), MidpointRounding.AwayFromZero)}%";

    private static string FormatTemp(double? value) =>
        value is null || !double.IsFinite(value.Value)
            ? Loc.L("н/д", "n/a")
            : $"{(int)Math.Round(value.Value, MidpointRounding.AwayFromZero)}°C";

    private void OnTrayMouseUp(object? sender, MouseEventArgs e)
    {
        if (e.Button != MouseButtons.Left)
        {
            return;
        }

        long now = Environment.TickCount64;
        if (_panel.Visible)
        {
            _panel.HidePanel(resetPage: true);
            return;
        }

        // Clicking a tray icon while the popup was open first deactivates (and hides) the popup.
        // Don't immediately reopen it on the mouse-up that belongs to the same click.
        if (now - _panel.LastDeactivateHideTick < 350)
        {
            return;
        }

        ShowPanel(infoPage: false);
    }

    private void ShowPanel(bool infoPage)
    {
        if (_disposed)
        {
            return;
        }

        Screen screen = Screen.FromPoint(Cursor.Position);
        _panel.ShowAt(screen, sensorsInfoPage: infoPage);
    }

    private void QueueShowPanel(bool infoPage)
    {
        if (_disposed || !_panel.IsHandleCreated)
        {
            return;
        }

        // Let the context menu finish closing first; otherwise focus returns to the menu and the
        // freshly opened popup would immediately deactivate.
        _panel.BeginInvoke(new Action(() => ShowPanel(infoPage)));
    }

    private void OnPanelPinnedChanged(bool pinned)
    {
        _settings.Pinned = pinned;
        if (pinned && _panel.Visible)
        {
            _settings.PanelX = _panel.Left;
            _settings.PanelY = _panel.Top;
            _panel.SavedLocation = _panel.Location;
        }

        _settings.Save();
        SyncMenuChecks();
    }

    private void OnPanelLocationCommitted(Point location)
    {
        _settings.PanelX = location.X;
        _settings.PanelY = location.Y;
        _settings.Save();
    }

    private void ToggleTopMost()
    {
        _settings.PanelTopMost = !_settings.PanelTopMost;
        _panel.AlwaysOnTop = _settings.PanelTopMost;
        _settings.Save();
        SyncMenuChecks();
    }

    private void SetPanelOpacity(int percent)
    {
        _settings.PanelOpacityPercent = percent;
        _panel.OpacityPercent = percent;
        _settings.Save();
        SyncMenuChecks();
    }

    private void ToggleFanAlert()
    {
        if (_settings.FanAlertEnabled)
        {
            _settings.FanAlertEnabled = false;
            _settings.Save();
            _fanAlert.UpdateConfig(FanAlertConfig.FromSettings(_settings));
            SyncMenuChecks();
            return;
        }

        FanAlertConfig current = FanAlertConfig.FromSettings(_settings);
        if (!current.IsConfigured)
        {
            OpenFanAlertSettings(enableOnSave: true);
            return;
        }

        _settings.FanAlertEnabled = true;
        _settings.Save();
        _fanAlert.UpdateConfig(FanAlertConfig.FromSettings(_settings));
        SyncMenuChecks();
    }

    private void OpenFanAlertSettings(bool enableOnSave = false)
    {
        FanAlertConfig initial = FanAlertConfig.FromSettings(_settings);
        if (enableOnSave)
        {
            initial = initial with { Enabled = true };
        }

        using var form = new FanAlertSettingsForm(initial);
        if (form.ShowDialog() != DialogResult.OK)
        {
            return;
        }

        FanAlertConfig result = form.Result;
        _settings.FanAlertEnabled = result.Enabled;
        _settings.FanAlertEmail = result.RecipientEmail;
        _settings.SmtpHost = result.SmtpHost;
        _settings.SmtpPort = result.SmtpPort;
        _settings.SmtpUseSsl = result.UseSsl;
        _settings.SmtpUser = result.SmtpUser;
        _settings.SmtpPasswordProtected = SecretProtector.Protect(result.Password);
        _settings.Save();
        _fanAlert.UpdateConfig(FanAlertConfig.FromSettings(_settings));
        SyncMenuChecks();
    }

    private void TogglePinFromMenu()
    {
        bool newValue = !_panel.Pinned;
        _panel.Pinned = newValue;
        if (newValue)
        {
            QueueShowPanel(infoPage: false);
        }
        else
        {
            _panel.HidePanel(resetPage: true);
        }
    }

    private void ToggleAutostart()
    {
        bool target = !Autostart.IsEnabled();
        if (!Autostart.SetEnabled(target))
        {
            MessageBox.Show(
                Loc.L(
                    "Не удалось изменить параметр автозапуска. Проверьте права администратора или политики безопасности системы.",
                    "Could not change the autostart setting. Check administrator rights or system policies."),
                "TrayMonitor",
                MessageBoxButtons.OK,
                MessageBoxIcon.Warning);
        }

        SyncMenuChecks();
    }

    private void SetTrayMetric(TrayMetric metric)
    {
        _settings.TrayMetric = metric;
        _settings.Save();
        if (_lastSnapshot is not null)
        {
            UpdateTray(_lastSnapshot);
        }

        SyncMenuChecks();
    }

    private void SetInterval(int milliseconds)
    {
        _settings.UpdateIntervalMs = milliseconds;
        _settings.Save();
        _sensors.SetInterval(milliseconds);
        SyncMenuChecks();
    }

    private void SetLanguage(AppLanguage language)
    {
        if (_settings.Language == language)
        {
            SyncMenuChecks();
            return;
        }

        _settings.Language = language;
        _settings.Save();
        Loc.SetLanguage(language);
        ApplyMenuLanguage();
        SyncMenuChecks();
        _panel.Invalidate();
        if (_lastSnapshot is not null)
        {
            UpdateTray(_lastSnapshot);
        }
    }

    private void ApplyMenuLanguage()
    {
        _miOpen.Text = Loc.L("Открыть панель", "Open panel");
        _traySubmenu.Text = Loc.L("Значок в трее", "Tray icon");
        _miTrayBoth.Text = Loc.L("Температура ЦП и ГП (два значка)", "CPU & GPU temperature (two icons)");
        _miTrayMax.Text = Loc.L("Максимальная температура", "Maximum temperature");
        _miTrayCpuTemp.Text = Loc.L("Температура ЦП", "CPU temperature");
        _miTrayGpuTemp.Text = Loc.L("Температура ГП", "GPU temperature");
        _miTrayCpuLoad.Text = Loc.L("Загрузка ЦП", "CPU load");
        _miTrayGpuLoad.Text = Loc.L("Загрузка ГП", "GPU load");
        _intervalSubmenu.Text = Loc.L("Обновление", "Update interval");
        _miInterval1.Text = Loc.L("Каждую секунду", "Every second");
        _miInterval2.Text = Loc.L("Каждые 2 секунды", "Every 2 seconds");
        _miInterval5.Text = Loc.L("Каждые 5 секунд", "Every 5 seconds");
        _miPin.Text = "TempPanel";
        _miTopMost.Text = Loc.L("Поверх всех окон", "Always on top");
        _opacitySubmenu.Text = Loc.L("Прозрачность", "Opacity");
        _miFanAlertEnabled.Text = Loc.L("Оповещать, если вентилятор остановлен", "Alert if the fan stops");
        _miFanAlertSettings.Text = Loc.L("Email для оповещения…", "Alert email…");
        _miAutostart.Text = Loc.L("Запускать при входе в Windows", "Start with Windows");
        _languageSubmenu.Text = Loc.L("Язык", "Language");
        _miLanguageSystem.Text = Loc.L("Системный (Windows)", "System (Windows)");
        _miLanguageRussian.Text = "Русский";
        _miLanguageEnglish.Text = "English";
        _miAbout.Text = Loc.L("О датчиках…", "About sensors…");
        _miExit.Text = Loc.L("Выход", "Exit");
    }

    private void SyncMenuChecks()
    {
        if (_disposed)
        {
            return;
        }

        _miTrayBoth.Checked = _settings.TrayMetric == TrayMetric.BothTemperatures;
        _miTrayMax.Checked = _settings.TrayMetric == TrayMetric.MaxTemperature;
        _miTrayCpuTemp.Checked = _settings.TrayMetric == TrayMetric.CpuTemperature;
        _miTrayGpuTemp.Checked = _settings.TrayMetric == TrayMetric.GpuTemperature;
        _miTrayCpuLoad.Checked = _settings.TrayMetric == TrayMetric.CpuLoad;
        _miTrayGpuLoad.Checked = _settings.TrayMetric == TrayMetric.GpuLoad;

        _miInterval1.Checked = _settings.UpdateIntervalMs == 1000;
        _miInterval2.Checked = _settings.UpdateIntervalMs == 2000;
        _miInterval5.Checked = _settings.UpdateIntervalMs == 5000;

        _miPin.Checked = _panel.Pinned;
        _miTopMost.Checked = _settings.PanelTopMost;
        _miOpacity100.Checked = _settings.PanelOpacityPercent == 100;
        _miOpacity90.Checked = _settings.PanelOpacityPercent == 90;
        _miOpacity80.Checked = _settings.PanelOpacityPercent == 80;
        _miOpacity70.Checked = _settings.PanelOpacityPercent == 70;
        _miOpacity60.Checked = _settings.PanelOpacityPercent == 60;
        _miOpacity50.Checked = _settings.PanelOpacityPercent == 50;
        _miFanAlertEnabled.Checked = _settings.FanAlertEnabled;
        _miAutostart.Checked = Autostart.IsEnabled();
        _miLanguageSystem.Checked = _settings.Language == AppLanguage.System;
        _miLanguageRussian.Checked = _settings.Language == AppLanguage.Russian;
        _miLanguageEnglish.Checked = _settings.Language == AppLanguage.English;
    }

    private void ShowListenerLoop()
    {
        try
        {
            WaitHandle[] handles = { _showEvent, _exitRequestEvent, _stopListenerEvent };
            while (true)
            {
                int index = WaitHandle.WaitAny(handles);
                if (index == 2)
                {
                    break;
                }

                try
                {
                    if (_panel.IsHandleCreated && !_panel.IsDisposed)
                    {
                        if (index == 0)
                        {
                            _panel.BeginInvoke(new Action(() => ShowPanel(infoPage: false)));
                        }
                        else if (index == 1)
                        {
                            // Another process ran "TrayMonitor.exe --exit": shut down gracefully and remove the icons.
                            _panel.BeginInvoke(new Action(ExitApplication));
                            break;
                        }
                    }
                }
                catch (ObjectDisposedException)
                {
                    break;
                }
                catch (InvalidOperationException)
                {
                    // window handle is gone; exit
                    break;
                }
            }
        }
        catch (ObjectDisposedException)
        {
            // shutting down
        }
    }

    private void ExitApplication()
    {
        if (_disposed)
        {
            return;
        }

        ExitThread();
    }

    protected override void ExitThreadCore()
    {
        DisposeResources();
        base.ExitThreadCore();
    }

    public void DisposeResources()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;

        try { _startupTimer.Stop(); _startupTimer.Dispose(); } catch { /* ignore */ }
        try { _pollTimer.Stop(); _pollTimer.Dispose(); } catch { /* ignore */ }

        try { _cpuSlot.Notify.MouseUp -= OnTrayMouseUp; } catch { /* ignore */ }
        try { _gpuSlot.Notify.MouseUp -= OnTrayMouseUp; } catch { /* ignore */ }
        try { _cpuSlot.Dispose(); } catch { /* ignore */ }
        try { _gpuSlot.Dispose(); } catch { /* ignore */ }

        try { _stopListenerEvent.Set(); } catch { /* ignore */ }
        try { _showListener.Join(500); } catch { /* ignore */ }

        try { _menu.Dispose(); } catch { /* ignore */ }
        _menuFont.Dispose();

        try { _panel.PinnedChanged -= OnPanelPinnedChanged; _panel.LocationCommitted -= OnPanelLocationCommitted; _panel.Dispose(); } catch { /* ignore */ }
        try { _sensors.Dispose(); } catch { /* ignore */ }
        try { _fanAlert.Dispose(); } catch { /* ignore */ }

        _stopListenerEvent.Dispose();
    }
}
