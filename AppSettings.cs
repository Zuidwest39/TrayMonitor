using System.Text.Json;
using System.Text.Json.Serialization;

namespace TrayMonitor;

internal enum TrayMetric
{
    BothTemperatures,
    MaxTemperature,
    CpuTemperature,
    GpuTemperature,
    CpuLoad,
    GpuLoad,
}

internal sealed class AppSettings
{
    // Version 2 introduced the default two-icon tray mode (CPU + GPU temperature) and the compact panel.
    // Version 3 adds the desktop panel settings (position, opacity, always-on-top).
    // Version 4 adds fan-stopped email notification and SMTP settings.
    // Version 5 adds the UI language setting.
    private const int CurrentVersion = 5;

    public int? Version { get; set; }

    public TrayMetric TrayMetric { get; set; } = TrayMetric.BothTemperatures;

    public int UpdateIntervalMs { get; set; } = 1000;

    public bool Pinned { get; set; }

    public int PanelOpacityPercent { get; set; } = 100;

    public bool PanelTopMost { get; set; } = true;

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? PanelX { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? PanelY { get; set; }

    public bool FanAlertEnabled { get; set; }

    public string FanAlertEmail { get; set; } = string.Empty;

    public string SmtpHost { get; set; } = string.Empty;

    public int SmtpPort { get; set; } = 587;

    public bool SmtpUseSsl { get; set; } = true;

    public string SmtpUser { get; set; } = string.Empty;

    public string SmtpPasswordProtected { get; set; } = string.Empty;

    public AppLanguage Language { get; set; } = AppLanguage.System;

    [JsonIgnore]
    public static string SettingsDirectory =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "TrayMonitor");

    [JsonIgnore]
    public static string SettingsPath => Path.Combine(SettingsDirectory, "settings.json");

    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
    };

    public static AppSettings Load()
    {
        try
        {
            if (File.Exists(SettingsPath))
            {
                string json = File.ReadAllText(SettingsPath);
                AppSettings? loaded = JsonSerializer.Deserialize<AppSettings>(json, SerializerOptions);
                if (loaded is not null)
                {
                    loaded.Normalize();
                    return loaded;
                }
            }
        }
        catch
        {
            // Corrupted or unreadable settings: fall back to defaults.
        }

        var defaults = new AppSettings();
        defaults.Normalize();
        return defaults;
    }

    public void Normalize()
    {
        bool legacyTrayDefault = Version is null || Version.Value < 2;

        if (!Enum.IsDefined(TrayMetric))
        {
            TrayMetric = TrayMetric.BothTemperatures;
        }
        else if (legacyTrayDefault && TrayMetric == TrayMetric.MaxTemperature)
        {
            // In version 1 "MaxTemperature" was the built-in default (one icon). Upgrade it to the new
            // default: two icons with CPU and GPU temperatures. Explicit non-default choices are kept.
            TrayMetric = TrayMetric.BothTemperatures;
        }

        Version = CurrentVersion;

        // Only the intervals offered by the "Обновление" menu are valid.
        if (UpdateIntervalMs is not (1000 or 2000 or 5000))
        {
            UpdateIntervalMs = 1000;
        }

        // Only the opacity steps offered by the "Прозрачность" submenu are valid.
        if (PanelOpacityPercent is not (50 or 60 or 70 or 80 or 90 or 100))
        {
            PanelOpacityPercent = 100;
        }

        if (PanelX is null || PanelY is null
            || Math.Abs(PanelX.Value) > 100_000 || Math.Abs(PanelY.Value) > 100_000)
        {
            PanelX = null;
            PanelY = null;
        }

        FanAlertEmail = (FanAlertEmail ?? string.Empty).Trim();
        SmtpHost = (SmtpHost ?? string.Empty).Trim();
        SmtpUser = (SmtpUser ?? string.Empty).Trim();
        SmtpPasswordProtected ??= string.Empty;
        if (SmtpPort is < 1 or > 65535)
        {
            SmtpPort = 587;
        }

        if (!Enum.IsDefined(Language))
        {
            Language = AppLanguage.System;
        }
    }

    public void Save()
    {
        try
        {
            Normalize();
            Directory.CreateDirectory(SettingsDirectory);
            string tempPath = SettingsPath + ".tmp";
            File.WriteAllText(tempPath, JsonSerializer.Serialize(this, SerializerOptions));
            File.Move(tempPath, SettingsPath, overwrite: true);
        }
        catch
        {
            // Settings persistence must never crash the monitor.
        }
    }
}
