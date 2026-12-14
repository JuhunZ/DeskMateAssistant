using System.IO;
using System.Text.Json;

namespace DeskMateAssistant.Configuration;

public sealed class SettingsStore
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };
    private readonly string _settingsPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "DeskMateAssistant",
        "settings.json");

    public AppSettings Load()
    {
        if (!File.Exists(_settingsPath))
        {
            return new AppSettings();
        }

        using var stream = File.OpenRead(_settingsPath);
        var settings = JsonSerializer.Deserialize<AppSettings>(stream) ?? new AppSettings();
        settings.TextApiToken = WindowsSecretProtector.Unprotect(settings.ProtectedTextApiToken);
        settings.VisionApiToken = WindowsSecretProtector.Unprotect(settings.ProtectedVisionApiToken);
        settings.CosyVoiceToken = WindowsSecretProtector.Unprotect(settings.ProtectedCosyVoiceToken);
        return settings;
    }

    public void Save(AppSettings settings)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_settingsPath)!);
        settings.ProtectedTextApiToken = WindowsSecretProtector.Protect(settings.TextApiToken);
        settings.ProtectedVisionApiToken = WindowsSecretProtector.Protect(settings.VisionApiToken);
        settings.ProtectedCosyVoiceToken = WindowsSecretProtector.Protect(settings.CosyVoiceToken);
        using var stream = File.Create(_settingsPath);
        JsonSerializer.Serialize(stream, settings, JsonOptions);
    }
}
