using System.Windows;
using DocuLife.App.Services;
using DocuLife.App.ViewModels;
using DocuLife.Core.Settings;
using DocuLife.Core.Storage;

namespace DocuLife.App.Views;

public partial class RecoveryDialog : Window
{
    private readonly List<RecoveryRowItem> _rows;

    public RecoveryDialog(IReadOnlyList<RecoveryEntry> entries, AppThemePreference theme)
    {
        InitializeComponent();
        MicaHelper.ApplyWindowBackdrop(this, theme);

        _rows = entries.Select(e => new RecoveryRowItem(e)).ToList();
        EntriesList.ItemsSource = _rows;
    }

    public IReadOnlyList<RecoveryEntry> SelectedEntries { get; private set; } = [];
    public IReadOnlyList<RecoveryEntry> DiscardedEntries { get; private set; } = [];

    private void OnRecoverSelectedClick(object sender, RoutedEventArgs e)
    {
        SelectedEntries = _rows.Where(r => r.IsSelected).Select(r => r.Entry).ToList();
        DiscardedEntries = _rows.Where(r => !r.IsSelected).Select(r => r.Entry).ToList();
        DialogResult = true;
    }

    private void OnDiscardAllClick(object sender, RoutedEventArgs e)
    {
        SelectedEntries = [];
        DiscardedEntries = _rows.Select(r => r.Entry).ToList();
        DialogResult = true;
    }

    private sealed class RecoveryRowItem : ObservableObject
    {
        private bool _isSelected = true;

        public RecoveryRowItem(RecoveryEntry entry)
        {
            Entry = entry;
            Subtitle = $"{entry.OriginalPath ?? "Unsaved document"} · Saved {entry.SavedUtc.ToLocalTime():g}";
            DisplayLabel = $"Recover {entry.DisplayName}";
        }

        public RecoveryEntry Entry { get; }
        public string Subtitle { get; }
        public string DisplayLabel { get; }

        public bool IsSelected
        {
            get => _isSelected;
            set => SetProperty(ref _isSelected, value);
        }
    }
}
