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
    public DateTimeOffset? FirstLaunchUtc { get; init; }
    public bool IsLicensed { get; init; }
    public string? LicenseReceipt { get; init; }
    public IReadOnlyList<string> LastOpenTabPaths { get; init; } = [];
    public double? WindowLeft { get; init; }
    public double? WindowTop { get; init; }
    public double? WindowWidth { get; init; }
    public double? WindowHeight { get; init; }
    public bool IsWindowMaximized { get; init; }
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
    private readonly Lock _sync = new();

    public JsonSettingsStore(AppPaths paths)
    {
        _settingsPath = paths.SettingsPath;
    }

    public AppSettings Load()
    {
        lock (_sync)
        {
            if (!File.Exists(_settingsPath))
            {
                return new AppSettings();
            }

            string json = File.ReadAllText(_settingsPath);
            var loaded = JsonSerializer.Deserialize<AppSettings>(json, SerializerOptions);
            if (loaded is null)
            {
                return new AppSettings();
            }

            return loaded.LastOpenTabPaths is null
                ? loaded with { LastOpenTabPaths = [] }
                : loaded;
        }
    }

    public void Save(AppSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);

        lock (_sync)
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
}
