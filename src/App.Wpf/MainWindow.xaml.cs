using System.Windows;
using DocuLife.Core;
using DocuLife.Core.Settings;
using DocuLife.Core.Storage;

namespace DocuLife.App;

public partial class MainWindow : Window
{
    public MainWindow(AppPaths paths, ISettingsStore settingsStore, IDocumentIndex documentIndex)
    {
        InitializeComponent();
        var settings = settingsStore.Load();
        int recentCount = documentIndex.GetRecent().Count;
        StatusText.Text = $"Offline-ready · Theme: {settings.Theme} · Indexed docs: {recentCount} · Data: {paths.RootDirectory}";
    }
}
