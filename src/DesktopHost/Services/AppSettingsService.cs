using System.IO;
using System.Security.Cryptography;
using System.Text;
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

    public TranslateBallSettings SetTranslationRouting(string mode, string provider)
    {
        Current.TranslationMode = NormalizeTranslationMode(mode);
        Current.OnlineProvider = NormalizeOnlineProvider(provider);
        Save();
        return Current;
    }

    public TranslateBallSettings SetProviderCredentials(string provider, string appId, string secret, string apiKey)
    {
        switch (NormalizeOnlineProvider(provider))
        {
            case "google":
                if (!string.IsNullOrWhiteSpace(apiKey))
                {
                    Current.GoogleApiKey = ProtectSecret(apiKey);
                }
                break;
            default:
                if (!string.IsNullOrWhiteSpace(appId))
                {
                    Current.BaiduAppId = appId.Trim();
                }

                if (!string.IsNullOrWhiteSpace(secret))
                {
                    Current.BaiduSecret = ProtectSecret(secret);
                }
                break;
        }

        Save();
        return Current;
    }

    public ProviderConfigurationState GetProviderConfigurationState()
    {
        return new ProviderConfigurationState(
            BaiduConfigured: !string.IsNullOrWhiteSpace(Current.BaiduAppId) &&
                             !string.IsNullOrWhiteSpace(UnprotectSecret(Current.BaiduSecret)),
            GoogleConfigured: true,
            MicrosoftConfigured: true);
    }

    public object GetSidecarProviderConfigs()
    {
        return new
        {
            baidu = new
            {
                appId = Current.BaiduAppId,
                secret = UnprotectSecret(Current.BaiduSecret)
            },
            google = new
            {
                apiKey = UnprotectSecret(Current.GoogleApiKey)
            },
            microsoft = new { }
        };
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

    public static string NormalizeTranslationMode(string? mode)
    {
        return string.Equals(mode, "online", StringComparison.OrdinalIgnoreCase)
            ? "online"
            : string.Equals(mode, "offline", StringComparison.OrdinalIgnoreCase)
                ? "offline"
                : "auto";
    }

    public static string NormalizeOnlineProvider(string? provider)
    {
        return string.Equals(provider, "google", StringComparison.OrdinalIgnoreCase)
            ? "google"
            : string.Equals(provider, "microsoft", StringComparison.OrdinalIgnoreCase)
                ? "microsoft"
                : "baidu";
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
                    settings.TranslationMode = NormalizeTranslationMode(settings.TranslationMode);
                    settings.OnlineProvider = NormalizeOnlineProvider(settings.OnlineProvider);
                    return settings;
                }
            }
        }
        catch
        {
        }

        return new TranslateBallSettings();
    }

    private static string ProtectSecret(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return string.Empty;
        }

        var protectedBytes = ProtectedData.Protect(
            Encoding.UTF8.GetBytes(value.Trim()),
            optionalEntropy: null,
            DataProtectionScope.CurrentUser);
        return Convert.ToBase64String(protectedBytes);
    }

    private static string UnprotectSecret(string? protectedValue)
    {
        if (string.IsNullOrWhiteSpace(protectedValue))
        {
            return string.Empty;
        }

        try
        {
            var bytes = ProtectedData.Unprotect(
                Convert.FromBase64String(protectedValue),
                optionalEntropy: null,
                DataProtectionScope.CurrentUser);
            return Encoding.UTF8.GetString(bytes);
        }
        catch
        {
            return string.Empty;
        }
    }
}

public sealed class TranslateBallSettings
{
    public string SizePreset { get; set; } = "compact";
    public bool PanelPinned { get; set; }
    public string TranslationMode { get; set; } = "auto";
    public string OnlineProvider { get; set; } = "baidu";
    public string BaiduAppId { get; set; } = string.Empty;
    public string BaiduSecret { get; set; } = string.Empty;
    public string GoogleApiKey { get; set; } = string.Empty;
}

public sealed record ProviderConfigurationState(bool BaiduConfigured, bool GoogleConfigured, bool MicrosoftConfigured);

public sealed record WindowSizePreset(
    string Name,
    double PanelWidth,
    double PanelHeight,
    double PanelMinWidth,
    double PanelMinHeight,
    double BallSize);
