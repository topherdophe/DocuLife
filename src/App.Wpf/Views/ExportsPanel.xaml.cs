using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using DocuLife.Core.Export;
using Serilog;

namespace DocuLife.App.Views;

public partial class ExportsPanel : UserControl
{
    private IExportHistoryStore? _historyStore;

    public ExportsPanel()
    {
        InitializeComponent();
    }

    public event EventHandler? CloseRequested;

    public void Refresh(IExportHistoryStore historyStore)
    {
        _historyStore = historyStore ?? throw new ArgumentNullException(nameof(historyStore));
        IReadOnlyList<ExportRecord> records = historyStore.GetRecent(50);
        var rows = records.Select(r => new ExportRowItem(r)).ToList();

        ExportsList.ItemsSource = rows;
        EmptyStateText.Visibility = rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        ClearButton.IsEnabled = rows.Count > 0;
        FeedbackText.Visibility = Visibility.Collapsed;
    }

    private void OnClearClick(object sender, RoutedEventArgs e)
    {
        if (_historyStore is null)
        {
            return;
        }

        _historyStore.Clear();
        Refresh(_historyStore);
    }

    private void OnCloseClick(object sender, RoutedEventArgs e)
    {
        CloseRequested?.Invoke(this, EventArgs.Empty);
    }

    private void OnOpenExportClick(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: ExportRowItem row })
        {
            return;
        }

        string path = row.Record.OutputPath;
        if (!File.Exists(path))
        {
            ShowFeedback($"File not found: '{path}'.");
            return;
        }

        try
        {
            FeedbackText.Visibility = Visibility.Collapsed;
            Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Failed to open exported file {Path}", path);
            ShowFeedback($"Could not open file: {ex.Message}");
        }
    }

    private void OnShowInFolderClick(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: ExportRowItem row })
        {
            return;
        }

        string path = row.Record.OutputPath;
        if (!File.Exists(path))
        {
            ShowFeedback($"File not found: '{path}'.");
            return;
        }

        try
        {
            FeedbackText.Visibility = Visibility.Collapsed;
            Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{path}\"")
            {
                UseShellExecute = true
            });
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Failed to reveal exported file in Explorer: {Path}", path);
            ShowFeedback($"Could not open folder: {ex.Message}");
        }
    }

    private void ShowFeedback(string message)
    {
        FeedbackText.Text = message;
        FeedbackText.Visibility = Visibility.Visible;
    }

    private sealed class ExportRowItem
    {
        public ExportRowItem(ExportRecord record)
        {
            Record = record;
            CanOpen = string.Equals(record.Status, "Succeeded", StringComparison.OrdinalIgnoreCase);

            string formatLabel = record.Format.ToString().ToUpperInvariant();
            string sizeLabel = record.ByteCount >= 1024
                ? $"{record.ByteCount / 1024.0:0.#} KB"
                : $"{record.ByteCount} B";
            string pagePart = record.PageCount > 0 ? $" · {record.PageCount} page(s)" : string.Empty;
            DetailsLine = $"{formatLabel} · {sizeLabel}{pagePart}";

            string timeLabel = record.CreatedUtc.ToLocalTime().ToString("g");
            StatusLine = string.IsNullOrWhiteSpace(record.ErrorMessage)
                ? $"{record.Status} · {timeLabel}"
                : $"{record.Status}: {record.ErrorMessage} · {timeLabel}";

            OpenButtonAutomationId = $"ExportOpenButton_{record.Id}";
            ShowInFolderButtonAutomationId = $"ExportShowInFolderButton_{record.Id}";
        }

        public ExportRecord Record { get; }
        public bool CanOpen { get; }
        public string DetailsLine { get; }
        public string StatusLine { get; }
        public string OpenButtonAutomationId { get; }
        public string ShowInFolderButtonAutomationId { get; }
    }
}
