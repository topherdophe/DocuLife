using System.Text.Json;

namespace DocuLife.Core.Settings;

public enum AppThemePreference
{
    System,
    Light,
    Dark
}

public sealed record AppSettings
{
    public AppThemePreference Theme { get; init; } = AppThemePreference.System;
    public int AutosaveIntervalSeconds { get; init; } = 30;
    public bool AssociateGdocFiles { get; init; } = false;
    public bool ReopenTabsOnStartup { get; init; } = true;
    public int MaxOpenTabs { get; init; } = 20;
    public string? DefaultExportDirectory { get; init; }
}

public interface ISettingsStore
{
    AppSettings Load();
    void Save(AppSettings settings);
}

public sealed class JsonSettingsStore : ISettingsStore
{
    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        WriteIndented = true
    };

    private readonly string _settingsPath;

    public JsonSettingsStore(AppPaths paths)
    {
        _settingsPath = paths.SettingsPath;
    }

    public AppSettings Load()
    {
        if (!File.Exists(_settingsPath))
        {
            return new AppSettings();
        }

        string json = File.ReadAllText(_settingsPath);
        return JsonSerializer.Deserialize<AppSettings>(json, SerializerOptions) ?? new AppSettings();
    }

    public void Save(AppSettings settings)
    {
        string? dir = Path.GetDirectoryName(_settingsPath);
        if (!string.IsNullOrWhiteSpace(dir))
        {
            Directory.CreateDirectory(dir);
        }

        string tempPath = _settingsPath + ".tmp";
        string json = JsonSerializer.Serialize(settings, SerializerOptions);
        File.WriteAllText(tempPath, json);
        File.Move(tempPath, _settingsPath, overwrite: true);
    }
}
