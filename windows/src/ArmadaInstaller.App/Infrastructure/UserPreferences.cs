using System;
using System.IO;
using System.Text.Json;

namespace ArmadaInstaller.App.Infrastructure;

/// <summary>
/// Tiny persisted preference set (theme and UI language), stored beside Freedom's convention
/// at <c>%LOCALAPPDATA%\ArmadaInstaller\settings.json</c>.
/// </summary>
public sealed class UserPreferences
{
    public string Theme { get; set; } = "dark";

    /// <summary>zh-CN or en; missing, unknown and damaged values fall back to zh-CN.</summary>
    public string Language { get; set; } = Localization.DefaultLanguage;

    private static string SettingsPath =>
        Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "ArmadaInstaller", "settings.json");

    public static UserPreferences Load()
    {
        try
        {
            if (File.Exists(SettingsPath))
            {
                UserPreferences preferences =
                    JsonSerializer.Deserialize<UserPreferences>(File.ReadAllText(SettingsPath))
                    ?? new UserPreferences();
                preferences.Language = Localization.NormalizeLanguage(preferences.Language);
                return preferences;
            }
        }
        catch (Exception)
        {
            // A broken preference file must never block startup.
        }

        return new UserPreferences();
    }

    public void Save()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(SettingsPath)!);
            File.WriteAllText(SettingsPath, JsonSerializer.Serialize(this));
        }
        catch (Exception)
        {
            // Preferences are best-effort.
        }
    }
}
