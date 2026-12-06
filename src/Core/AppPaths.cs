namespace DocuLife.Core;

public sealed record AppPaths(string RootDirectory)
{
    public string DatabasePath => Path.Combine(RootDirectory, "doculife.db");
    public string SettingsPath => Path.Combine(RootDirectory, "settings.json");
    public string LogsDirectory => Path.Combine(RootDirectory, "logs");
    public string VersionsDirectory => Path.Combine(RootDirectory, "versions");
    public string RecoveryDirectory => Path.Combine(RootDirectory, "recovery");

    public static AppPaths Default()
    {
        string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        return new AppPaths(Path.Combine(localAppData, "DocuLife"));
    }

    public void EnsureDirectoriesExist()
    {
        Directory.CreateDirectory(RootDirectory);
        Directory.CreateDirectory(LogsDirectory);
        Directory.CreateDirectory(VersionsDirectory);
        Directory.CreateDirectory(RecoveryDirectory);
    }
}
