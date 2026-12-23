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
    private const int CurrentVersion = 2;

    public int? Version { get; set; }

    public TrayMetric TrayMetric { get; set; } = TrayMetric.BothTemperatures;

    public int UpdateIntervalMs { get; set; } = 1000;

    public bool Pinned { get; set; }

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
        bool legacy = Version is null || Version.Value < CurrentVersion;

        if (!Enum.IsDefined(TrayMetric))
        {
            TrayMetric = TrayMetric.BothTemperatures;
        }
        else if (legacy && TrayMetric == TrayMetric.MaxTemperature)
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
