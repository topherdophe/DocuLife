using System.IO;
using System.Windows;
using System.Windows.Controls;
using DocuLife.App.Services;
using DocuLife.Core.Settings;
using DocuLife.Core.Storage;

namespace DocuLife.App.Views;

public partial class VersionHistoryDialog : Window
{
    private readonly bool _canEdit;

    public VersionHistoryDialog(
        string localPath,
        IReadOnlyList<DocumentVersionInfo> versions,
        AppThemePreference theme,
        bool canEdit = true)
    {
        _canEdit = canEdit;
        InitializeComponent();
        MicaHelper.ApplyWindowBackdrop(this, theme);

        DocumentTitleText.Text = canEdit
            ? $"Versions for {Path.GetFileName(localPath)}"
            : $"Versions for {Path.GetFileName(localPath)} (Read-Only — Trial Expired)";

        var items = versions
            .Select(v => new VersionRowItem(v))
            .ToList();

        VersionsList.ItemsSource = items;
        if (items.Count == 0)
        {
            EmptyStateText.Visibility = Visibility.Visible;
        }
        else
        {
            VersionsList.SelectedIndex = 0;
        }
    }

    public DocumentVersionInfo? SelectedVersion { get; private set; }

    private void OnSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        RestoreButton.IsEnabled = _canEdit && VersionsList.SelectedItem is VersionRowItem;
    }

    private void OnRestoreClick(object sender, RoutedEventArgs e)
    {
        if (VersionsList.SelectedItem is not VersionRowItem row)
        {
            return;
        }

        SelectedVersion = row.Info;
        DialogResult = true;
    }

    private sealed class VersionRowItem
    {
        public VersionRowItem(DocumentVersionInfo info)
        {
            Info = info;
            SavedLocalDisplay = info.CreatedUtc.ToLocalTime().ToString("g");
            Reason = info.Reason;
            SizeDisplay = $"{Math.Max(1, info.ByteLength / 1024.0):0.#} KB";
            ShaShort = info.Sha256.Length > 12 ? info.Sha256[..12] : info.Sha256;
        }

        public DocumentVersionInfo Info { get; }
        public string SavedLocalDisplay { get; }
        public string Reason { get; }
        public string SizeDisplay { get; }
        public string ShaShort { get; }
    }
}
