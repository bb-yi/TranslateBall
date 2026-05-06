using System.IO;
using System.Text.Json;

namespace DesktopHost.Services;

public sealed class AppSettingsService
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true
    };

    private readonly string _settingsPath;

    public AppSettingsService(AppPaths paths)
    {
        _settingsPath = Path.Combine(paths.LocalAppDataDirectory, "settings.json");
        Current = Load();
    }

    public TranslateBallSettings Current { get; private set; }

    public TranslateBallSettings SetPanelPinned(bool pinned)
    {
        Current.PanelPinned = pinned;
        Save();
        return Current;
    }

    public TranslateBallSettings SetSizePreset(string preset)
    {
        Current.SizePreset = NormalizeSizePreset(preset);
        Save();
        return Current;
    }

    public void Save()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_settingsPath)!);
        File.WriteAllText(_settingsPath, JsonSerializer.Serialize(Current, JsonOptions));
    }

    public static string NormalizeSizePreset(string? preset)
    {
        return string.Equals(preset, "mini", StringComparison.OrdinalIgnoreCase)
            ? "mini"
            : "compact";
    }

    public static WindowSizePreset GetWindowSizePreset(string? preset)
    {
        return NormalizeSizePreset(preset) == "mini"
            ? new WindowSizePreset("mini", PanelWidth: 640, PanelHeight: 320, PanelMinWidth: 420, PanelMinHeight: 260, BallSize: 48)
            : new WindowSizePreset("compact", PanelWidth: 780, PanelHeight: 380, PanelMinWidth: 420, PanelMinHeight: 260, BallSize: 56);
    }

    private TranslateBallSettings Load()
    {
        try
        {
            if (File.Exists(_settingsPath))
            {
                var settings = JsonSerializer.Deserialize<TranslateBallSettings>(
                    File.ReadAllText(_settingsPath),
                    JsonOptions);
                if (settings is not null)
                {
                    settings.SizePreset = NormalizeSizePreset(settings.SizePreset);
                    return settings;
                }
            }
        }
        catch
        {
        }

        return new TranslateBallSettings();
    }
}

public sealed class TranslateBallSettings
{
    public string SizePreset { get; set; } = "compact";
    public bool PanelPinned { get; set; }
}

public sealed record WindowSizePreset(
    string Name,
    double PanelWidth,
    double PanelHeight,
    double PanelMinWidth,
    double PanelMinHeight,
    double BallSize);
