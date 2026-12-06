using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using DocuLife.App.Editor;
using DocuLife.App.Services;
using DocuLife.App.ViewModels;
using DocuLife.App.Views;
using DocuLife.Core;
using DocuLife.Core.Export;
using DocuLife.Core.Formats;
using DocuLife.Core.Licensing;
using DocuLife.Core.Settings;
using DocuLife.Core.Storage;
using DocuLife.Editor;
using Microsoft.Win32;
using Serilog;

namespace DocuLife.App;

public partial class MainWindow : Window
{
    private enum WorkspacePane
    {
        Left,
        Right
    }

    private static readonly int[] ZoomSteps = [50, 75, 90, 100, 110, 125, 150, 175, 200];

    private readonly AppPaths _appPaths;
    private readonly ISettingsStore _settingsStore;
    private readonly IDocumentIndex _documentIndex;
    private readonly IVersionHistoryStore _versionHistoryStore;
    private readonly IRecoveryStore _recoveryStore;
    private readonly ITrialService _trialService;
    private readonly IDocumentFormatConverter _formatConverter;
    private readonly IDocumentExporter _documentExporter;
    private readonly IExportHistoryStore _exportHistoryStore;
    private readonly FileAssociationService _fileAssociationService;

    private readonly ObservableCollection<DocumentTabViewModel> _openTabs = [];
    private readonly HashSet<string> _tabsWithRecovery = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _autosaveLock = new(1, 1);
    private readonly DispatcherTimer _autosaveTimer;

    private AppSettings _settings;
    private AppThemePreference _currentTheme;
    private bool _isBenchmarkMode;
    private string? _startupFilePath;
    private bool _isHomeActive = true;
    private bool _isSplitView;
    private bool _isMiniWindow;
    private bool _isFullScreen;
    private bool _isFocusMode;
    private bool _isKeepOnTop;
    private bool _isExportsPanelOpen;
    private WorkspacePane _focusedPane = WorkspacePane.Left;

    private DocumentTabViewModel? _leftPaneTab;
    private DocumentTabViewModel? _rightPaneTab;

    private bool _suppressUiSelectionEvents;
    private bool _suppressToggleHandlers;
    private bool _allowClose;
    private bool _isClosingInProgress;
    private string? _pendingNotificationUrl;

    private int _lastFindMatchCount;
    private int _lastFindActiveIndex = -1;
    private string _lastFindQuery = string.Empty;

    private Rect _miniSavedBounds;
    private WindowStyle _miniSavedStyle;
    private WindowState _miniSavedState;

    private Rect _fullSavedBounds;
    private WindowStyle _fullSavedStyle;
    private WindowState _fullSavedState;
    private ResizeMode _fullSavedResizeMode;

    public MainWindow(
        AppPaths appPaths,
        ISettingsStore settingsStore,
        IDocumentIndex documentIndex,
        IVersionHistoryStore versionHistoryStore,
        IRecoveryStore recoveryStore,
        ITrialService trialService,
        IDocumentFormatConverter formatConverter,
        IDocumentExporter documentExporter,
        IExportHistoryStore exportHistoryStore,
        FileAssociationService fileAssociationService)
    {
        _appPaths = appPaths ?? throw new ArgumentNullException(nameof(appPaths));
        _settingsStore = settingsStore ?? throw new ArgumentNullException(nameof(settingsStore));
        _documentIndex = documentIndex ?? throw new ArgumentNullException(nameof(documentIndex));
        _versionHistoryStore = versionHistoryStore ?? throw new ArgumentNullException(nameof(versionHistoryStore));
        _recoveryStore = recoveryStore ?? throw new ArgumentNullException(nameof(recoveryStore));
        _trialService = trialService ?? throw new ArgumentNullException(nameof(trialService));
        _formatConverter = formatConverter ?? throw new ArgumentNullException(nameof(formatConverter));
        _documentExporter = documentExporter ?? throw new ArgumentNullException(nameof(documentExporter));
        _exportHistoryStore = exportHistoryStore ?? throw new ArgumentNullException(nameof(exportHistoryStore));
        _fileAssociationService = fileAssociationService ?? throw new ArgumentNullException(nameof(fileAssociationService));

        _suppressToggleHandlers = true;
        try
        {
            InitializeComponent();
        }
        finally
        {
            _suppressToggleHandlers = false;
        }

        _settings = _settingsStore.Load();
        _currentTheme = _settings.Theme;
        RestoreWindowBounds(_settings);
        MicaHelper.ApplyWindowBackdrop(this, _currentTheme);

        TabsItemsControl.ItemsSource = _openTabs;
        LeftPaneSelector.ItemsSource = _openTabs;
        RightPaneSelector.ItemsSource = _openTabs;

        SelectThemeInCombo(_currentTheme);
        RefreshHomeLists();
        UpdateTrialUi();
        UpdateWorkspaceLayout();

        _autosaveTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromSeconds(Math.Clamp(_settings.AutosaveIntervalSeconds, 5, 3600))
        };
        _autosaveTimer.Tick += OnAutosaveTimerTick;
        _autosaveTimer.Start();

        Loaded += OnWindowLoadedAsync;
    }

    public void ConfigureStartup(bool isBenchmarkMode, string? startupFilePath)
    {
        _isBenchmarkMode = isBenchmarkMode;
        _startupFilePath = startupFilePath;
    }

    public DocumentTabViewModel? ActiveTab =>
        _isHomeActive
            ? null
            : _isSplitView && _focusedPane == WorkspacePane.Right && _rightPaneTab is not null
                ? _rightPaneTab
                : _leftPaneTab;

    public IReadOnlyList<DocumentTabViewModel> OpenTabs => _openTabs;

    private async void OnWindowLoadedAsync(object sender, RoutedEventArgs e)
    {
        if (_isBenchmarkMode)
        {
            return;
        }

        try
        {
            await HandleStartupRecoveryAsync();

            if (!string.IsNullOrWhiteSpace(_startupFilePath) && File.Exists(_startupFilePath))
            {
                await OpenFilePathAsync(_startupFilePath);
            }
            else if (_settings.ReopenTabsOnStartup && _settings.LastOpenTabPaths.Count > 0)
            {
                foreach (string path in _settings.LastOpenTabPaths)
                {
                    if (_openTabs.Count >= _settings.MaxOpenTabs)
                    {
                        break;
                    }

                    if (File.Exists(path) &&
                        !_openTabs.Any(t => string.Equals(t.FilePath, path, StringComparison.OrdinalIgnoreCase)))
                    {
                        await OpenFilePathAsync(path);
                    }
                }
            }
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Error during startup initialization");
            ShowNotification($"Startup warning: {ex.Message}");
        }
    }

    private async Task HandleStartupRecoveryAsync()
    {
        IReadOnlyList<RecoveryEntry> pending = _recoveryStore.GetPendingRecoveries();
        if (pending.Count == 0)
        {
            return;
        }

        var dialog = new RecoveryDialog(pending, _currentTheme) { Owner = this };
        bool? accepted = dialog.ShowDialog();
        IReadOnlyList<RecoveryEntry> toRecover = accepted == true ? dialog.SelectedEntries : [];
        IReadOnlyList<RecoveryEntry> toDiscard = accepted == true ? dialog.DiscardedEntries : pending;

        foreach (RecoveryEntry discard in toDiscard)
        {
            await _recoveryStore.ClearRecoveryAsync(discard.TabId);
        }

        foreach (RecoveryEntry entry in toRecover)
        {
            if (_openTabs.Count >= _settings.MaxOpenTabs)
            {
                break;
            }

            try
            {
                byte[] bytes = await _recoveryStore.ReadRecoveryBytesAsync(entry.TabId);

                DocumentTabViewModel tab = await CreateAndLoadTabAsync(
                    bytes,
                    entry.DisplayName,
                    entry.OriginalPath,
                    originalImportPath: null,
                    suggestedSavePath: null);
                await _recoveryStore.ClearRecoveryAsync(entry.TabId);
                tab.IsDirty = true;
                tab.HasRecoveryData = true;
                ShowNotification($"Recovered '{entry.DisplayName}' from autosave. Save with Ctrl+S to commit changes.");
            }
            catch (Exception ex)
            {
                Log.Error(ex, "Failed to recover tab {TabId}", entry.TabId);
            }
        }
    }

    private void RestoreWindowBounds(AppSettings settings)
    {
        if (settings.WindowWidth is >= 380 and <= 4000)
        {
            Width = settings.WindowWidth.Value;
        }

        if (settings.WindowHeight is >= 320 and <= 3000)
        {
            Height = settings.WindowHeight.Value;
        }

        if (settings.WindowLeft is not null && settings.WindowTop is not null)
        {
            double left = settings.WindowLeft.Value;
            double top = settings.WindowTop.Value;
            double minLeft = SystemParameters.VirtualScreenLeft;
            double minTop = SystemParameters.VirtualScreenTop;
            double maxLeft = minLeft + SystemParameters.VirtualScreenWidth - 160;
            double maxTop = minTop + SystemParameters.VirtualScreenHeight - 120;

            if (left >= minLeft && left <= maxLeft && top >= minTop && top <= maxTop)
            {
                WindowStartupLocation = WindowStartupLocation.Manual;
                Left = left;
                Top = top;
            }
        }

        if (settings.IsWindowMaximized)
        {
            WindowState = WindowState.Maximized;
        }
    }

    private async Task<DocumentTabViewModel> CreateAndLoadTabAsync(
        byte[] docxBytes,
        string displayName,
        string? filePath,
        string? originalImportPath,
        string? suggestedSavePath)
    {
        bool prevHomeActive = _isHomeActive;
        DocumentTabViewModel? prevLeftTab = _leftPaneTab;
        DocumentTabViewModel? prevRightTab = _rightPaneTab;
        WorkspacePane prevFocusedPane = _focusedPane;
        bool prevSplitView = _isSplitView;

        string tabId = Guid.NewGuid().ToString("N");
        var engine = new WebView2DocumentEngine(_appPaths);
        var tab = new DocumentTabViewModel(tabId, displayName, engine)
        {
            FilePath = filePath,
            OriginalImportPath = originalImportPath,
            SuggestedSavePath = suggestedSavePath
        };

        void OnEngineMouseOrFocus(object? s, RoutedEventArgs e) => SetFocusedPaneForEngine(engine);

        engine.HostShortcutRequested += OnEngineHostShortcutRequested;
        engine.OpenFailed += OnEngineOpenFailed;
        engine.MetricsChanged += OnEngineMetricsChanged;
        engine.DirtyChanged += OnEngineDirtyChanged;
        engine.PreviewMouseDown += OnEngineMouseOrFocus;
        engine.PreviewGotKeyboardFocus += OnEngineMouseOrFocus;

        Grid.SetRow(engine, 1);
        Grid.SetColumn(engine, 0);
        engine.Visibility = Visibility.Collapsed;
        PersistentTabHostGrid.Children.Add(engine);

        _openTabs.Add(tab);

        if (_isSplitView && _focusedPane == WorkspacePane.Right)
        {
            _rightPaneTab = tab;
        }
        else
        {
            _leftPaneTab = tab;
            _focusedPane = WorkspacePane.Left;
        }

        _isHomeActive = false;
        UpdateWorkspaceLayout();

        try
        {
            TrialStatus trial = _trialService.GetStatus();
            await engine.SetThemeAsync(MicaHelper.ToWebColorMode(_currentTheme));
            await engine.SetReadOnlyAsync(!trial.CanEdit);
            tab.IsReadOnly = !trial.CanEdit;

            await engine.LoadAsync(docxBytes, displayName);
            if (!trial.CanEdit)
            {
                await engine.SetReadOnlyAsync(true);
            }

            UpdateStatusFromActiveTab();
            return tab;
        }
        catch
        {
            _openTabs.Remove(tab);
            PersistentTabHostGrid.Children.Remove(engine);

            engine.HostShortcutRequested -= OnEngineHostShortcutRequested;
            engine.OpenFailed -= OnEngineOpenFailed;
            engine.MetricsChanged -= OnEngineMetricsChanged;
            engine.DirtyChanged -= OnEngineDirtyChanged;
            engine.PreviewMouseDown -= OnEngineMouseOrFocus;
            engine.PreviewGotKeyboardFocus -= OnEngineMouseOrFocus;
            tab.Dispose();

            _leftPaneTab = prevLeftTab is not null && _openTabs.Contains(prevLeftTab)
                ? prevLeftTab
                : _openTabs.FirstOrDefault();
            _rightPaneTab = prevRightTab is not null && _openTabs.Contains(prevRightTab) && prevRightTab != _leftPaneTab
                ? prevRightTab
                : _openTabs.FirstOrDefault(t => t != _leftPaneTab);
            _focusedPane = prevFocusedPane;
            _isHomeActive = _openTabs.Count == 0 || prevHomeActive;

            if (_openTabs.Count == 0 && prevSplitView)
            {
                SetSplitView(false);
            }
            else
            {
                UpdateWorkspaceLayout();
            }

            throw;
        }
    }

    public async Task CreateBlankDocumentAsync()
    {
        if (!EnsureTabCapacity())
        {
            return;
        }

        try
        {
            byte[] blankBytes = _formatConverter.CreateBlankDocx();
            string name = GetNextUntitledFileName();

            DocumentTabViewModel tab = await CreateAndLoadTabAsync(
                blankBytes,
                name,
                filePath: null,
                originalImportPath: null,
                suggestedSavePath: null);

            await tab.Engine.FocusAsync();
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Failed to create blank document");
            ShowNotification($"Could not create blank document: {ex.Message}");
        }
    }

    public async Task OpenFilePathAsync(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath))
        {
            return;
        }

        string fullPath = Path.GetFullPath(filePath);
        if (!File.Exists(fullPath))
        {
            ShowNotification($"File not found: {fullPath}");
            return;
        }

        string ext = Path.GetExtension(fullPath);
        if (!SupportedDocumentFormats.IsSupportedOpenExtension(ext, includeGdoc: true))
        {
            ShowNotification($"Unsupported file type '{ext}'. Supported formats: .docx, .rtf, .txt, .md, .gdoc.");
            return;
        }

        if (string.Equals(ext, ".gdoc", StringComparison.OrdinalIgnoreCase))
        {
            HandleGdocOpen(fullPath);
            return;
        }

        DocumentTabViewModel? existing = _openTabs.FirstOrDefault(t =>
            string.Equals(t.FilePath, fullPath, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(t.OriginalImportPath, fullPath, StringComparison.OrdinalIgnoreCase));

        if (existing is not null)
        {
            ActivateTab(existing);
            return;
        }

        if (!EnsureTabCapacity())
        {
            return;
        }

        try
        {
            byte[] docxBytes = _formatConverter.ImportToDocx(fullPath);
            bool requiresSaveAs = SupportedDocumentFormats.RequiresSaveAsDocx(fullPath);
            string? suggestedSavePath = requiresSaveAs
                ? SupportedDocumentFormats.GetSuggestedDocxSavePath(fullPath)
                : null;

            DocumentTabViewModel tab = await CreateAndLoadTabAsync(
                docxBytes,
                Path.GetFileName(fullPath),
                filePath: requiresSaveAs ? null : fullPath,
                originalImportPath: requiresSaveAs ? fullPath : null,
                suggestedSavePath: suggestedSavePath);

            DocumentRecord? existingRecord = _documentIndex.GetByLocalPath(fullPath);
            tab.IsFavorite = existingRecord?.IsFavorite ?? false;
            _documentIndex.MarkOpened(fullPath);
            RefreshHomeLists();

            if (requiresSaveAs && suggestedSavePath is not null)
            {
                ShowNotification(
                    $"Imported '{Path.GetFileName(fullPath)}' as an editable .docx buffer. Saving (Ctrl+S) will prompt to save as '{Path.GetFileName(suggestedSavePath)}' without overwriting the original.");
            }
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Failed to open file {Path}", fullPath);
            ShowNotification($"Could not open '{Path.GetFileName(fullPath)}': {ex.Message}");
        }
    }

    private void HandleGdocOpen(string fullPath)
    {
        try
        {
            string json = File.ReadAllText(fullPath);
            if (!GdocFileParser.TryParse(json, out GdocMetadata? meta, out string? error) || meta is null)
            {
                ShowNotification($"Invalid .gdoc file: {error}");
                return;
            }

            string accountNote = string.IsNullOrWhiteSpace(meta.Email) ? string.Empty : $" (Account: {meta.Email})";
            string message = $"Google Drive Sync activates in Phase 5. '{Path.GetFileName(fullPath)}' points to Google Doc '{meta.DocId}'{accountNote}.";
            ShowNotification(
                message,
                actionLabel: string.IsNullOrWhiteSpace(meta.Url) ? null : "Open in Browser",
                actionUrl: meta.Url);
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Failed to parse .gdoc file {Path}", fullPath);
            ShowNotification($"Could not read .gdoc file: {ex.Message}");
        }
    }

    private bool EnsureTabCapacity()
    {
        if (_openTabs.Count < _settings.MaxOpenTabs)
        {
            return true;
        }

        ShowNotification($"Maximum of {_settings.MaxOpenTabs} open tabs reached. Close an open tab first.");
        return false;
    }

    private async Task<bool> SaveTabAsync(DocumentTabViewModel? tab, bool forceSaveAs)
    {
        if (tab is null)
        {
            return false;
        }

        TrialStatus trial = _trialService.GetStatus();
        if (!trial.CanEdit)
        {
            ShowNotification("Trial expired — editing and saving are disabled. Activate a license in Settings to save changes.");
            return false;
        }

        string? targetPath = tab.FilePath;
        if (forceSaveAs || string.IsNullOrWhiteSpace(targetPath))
        {
            string defaultFileName = tab.SuggestedSavePath is not null
                ? Path.GetFileName(tab.SuggestedSavePath)
                : Path.ChangeExtension(tab.DisplayName, ".docx");

            var dialog = new SaveFileDialog
            {
                Title = forceSaveAs ? "Save Document As" : "Save Document",
                Filter = "Word Document (*.docx)|*.docx",
                DefaultExt = ".docx",
                AddExtension = true,
                FileName = defaultFileName
            };

            string? initialDir = Path.GetDirectoryName(tab.FilePath ?? tab.SuggestedSavePath ?? tab.OriginalImportPath);
            if (!string.IsNullOrWhiteSpace(initialDir) && Directory.Exists(initialDir))
            {
                dialog.InitialDirectory = initialDir;
            }

            if (dialog.ShowDialog(this) != true)
            {
                return false;
            }

            targetPath = dialog.FileName;
        }

        try
        {
            byte[] bytes = await tab.Engine.SaveAsync();
            string? dir = Path.GetDirectoryName(targetPath);
            if (!string.IsNullOrWhiteSpace(dir))
            {
                Directory.CreateDirectory(dir);
            }

            string tempPath = targetPath + ".tmp";
            await File.WriteAllBytesAsync(tempPath, bytes);
            File.Move(tempPath, targetPath, overwrite: true);

            await _versionHistoryStore.SaveVersionAsync(targetPath, bytes, "ManualSave");

            tab.FilePath = targetPath;
            tab.OriginalImportPath = null;
            tab.SuggestedSavePath = null;
            tab.DisplayName = Path.GetFileName(targetPath);
            tab.HasRecoveryData = false;
            tab.Engine.MarkClean();

            await _recoveryStore.ClearRecoveryAsync(tab.TabId);
            _tabsWithRecovery.Remove(tab.TabId);

            _documentIndex.MarkOpened(targetPath);
            RefreshHomeLists();
            UpdateWorkspaceLayout();
            return true;
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Failed to save document {Path}", targetPath);
            ShowNotification($"Save failed: {ex.Message}");
            return false;
        }
    }

    private async Task<bool> CloseTabAsync(DocumentTabViewModel? tab)
    {
        if (tab is null)
        {
            return true;
        }

        if (tab.IsDirty && !tab.IsReadOnly)
        {
            ActivateTab(tab);
            MessageBoxResult prompt = MessageBox.Show(
                this,
                $"Save changes to '{tab.DisplayName}' before closing?",
                "Unsaved Changes",
                MessageBoxButton.YesNoCancel,
                MessageBoxImage.Warning);

            if (prompt == MessageBoxResult.Cancel)
            {
                return false;
            }

            if (prompt == MessageBoxResult.Yes)
            {
                bool saved = await SaveTabAsync(tab, forceSaveAs: false);
                if (!saved)
                {
                    return false;
                }
            }
        }

        await _recoveryStore.ClearRecoveryAsync(tab.TabId);
        _tabsWithRecovery.Remove(tab.TabId);

        int idx = _openTabs.IndexOf(tab);
        _openTabs.Remove(tab);
        PersistentTabHostGrid.Children.Remove(tab.Engine);

        tab.Engine.HostShortcutRequested -= OnEngineHostShortcutRequested;
        tab.Engine.OpenFailed -= OnEngineOpenFailed;
        tab.Engine.MetricsChanged -= OnEngineMetricsChanged;
        tab.Engine.DirtyChanged -= OnEngineDirtyChanged;
        tab.Dispose();

        if (_leftPaneTab == tab)
        {
            _leftPaneTab = _openTabs.Count > 0
                ? _openTabs[Math.Clamp(idx, 0, _openTabs.Count - 1)]
                : null;
        }

        if (_rightPaneTab == tab)
        {
            _rightPaneTab = _openTabs.FirstOrDefault(t => t != _leftPaneTab);
        }

        if (_openTabs.Count == 0)
        {
            _isHomeActive = true;
            if (_isSplitView)
            {
                SetSplitView(false);
            }
        }

        UpdateWorkspaceLayout();
        return true;
    }

    private void ActivateTab(DocumentTabViewModel tab)
    {
        _isHomeActive = false;
        if (_isSplitView && _focusedPane == WorkspacePane.Right)
        {
            if (_leftPaneTab == tab)
            {
                _focusedPane = WorkspacePane.Left;
            }
            else
            {
                _rightPaneTab = tab;
            }
        }
        else
        {
            if (_isSplitView && _rightPaneTab == tab)
            {
                _rightPaneTab = _leftPaneTab;
            }

            _leftPaneTab = tab;
            _focusedPane = WorkspacePane.Left;
        }

        UpdateWorkspaceLayout();
    }

    private void UpdateWorkspaceLayout()
    {
        if (_isHomeActive)
        {
            HomeView.Visibility = Visibility.Visible;
            WorkspaceArea.Visibility = Visibility.Collapsed;
            SetToggleChecked(HomeTabButton, true);
            RightPaneEmptyPlaceholder.Visibility = Visibility.Collapsed;

            foreach (DocumentTabViewModel t in _openTabs)
            {
                t.IsActive = false;
                t.Engine.Visibility = Visibility.Collapsed;
            }

            Title = "DocuLife — Offline Docs Editor";
            StatusDocumentText.Text = "Home";
            StatusPageText.Text = "Page 1 of 1";
            StatusWordCountText.Text = "0 words";
            UpdateActionButtonsEnabled();
            return;
        }

        HomeView.Visibility = Visibility.Collapsed;
        WorkspaceArea.Visibility = Visibility.Visible;
        SetToggleChecked(HomeTabButton, false);

        if (_leftPaneTab is null || !_openTabs.Contains(_leftPaneTab))
        {
            _leftPaneTab = _openTabs.FirstOrDefault();
        }

        if (_isSplitView)
        {
            SplitterCol.Width = new GridLength(6);
            RightPaneCol.Width = new GridLength(1, GridUnitType.Star);
            SplitViewDivider.Visibility = Visibility.Visible;
            LeftPaneHeader.Visibility = Visibility.Visible;
            RightPaneHeader.Visibility = Visibility.Visible;

            if (_rightPaneTab is null || !_openTabs.Contains(_rightPaneTab) || _rightPaneTab == _leftPaneTab)
            {
                _rightPaneTab = _openTabs.FirstOrDefault(t => t != _leftPaneTab);
            }

            RightPaneEmptyPlaceholder.Visibility = _rightPaneTab is null
                ? Visibility.Visible
                : Visibility.Collapsed;
        }
        else
        {
            SplitterCol.Width = new GridLength(0);
            RightPaneCol.Width = new GridLength(0);
            SplitViewDivider.Visibility = Visibility.Collapsed;
            LeftPaneHeader.Visibility = Visibility.Collapsed;
            RightPaneHeader.Visibility = Visibility.Collapsed;
            RightPaneEmptyPlaceholder.Visibility = Visibility.Collapsed;
        }

        DocumentTabViewModel? active = ActiveTab;
        foreach (DocumentTabViewModel t in _openTabs)
        {
            if (t == _leftPaneTab)
            {
                Grid.SetRow(t.Engine, 1);
                Grid.SetColumn(t.Engine, 0);
                t.Engine.Visibility = Visibility.Visible;
            }
            else if (_isSplitView && t == _rightPaneTab)
            {
                Grid.SetRow(t.Engine, 1);
                Grid.SetColumn(t.Engine, 2);
                t.Engine.Visibility = Visibility.Visible;
            }
            else
            {
                t.Engine.Visibility = Visibility.Collapsed;
            }

            t.IsActive = t == active;
        }

        var accent = TryFindResource("AccentFillColorDefaultBrush") as Brush ?? Brushes.DodgerBlue;
        var neutral = TryFindResource("ControlStrokeColorDefaultBrush") as Brush ?? Brushes.Gray;
        LeftPaneHeader.BorderBrush = _focusedPane == WorkspacePane.Left ? accent : neutral;
        RightPaneHeader.BorderBrush = _focusedPane == WorkspacePane.Right ? accent : neutral;

        _suppressUiSelectionEvents = true;
        try
        {
            LeftPaneSelector.SelectedItem = _leftPaneTab;
            RightPaneSelector.SelectedItem = _rightPaneTab;
        }
        finally
        {
            _suppressUiSelectionEvents = false;
        }

        Title = active is not null
            ? $"{active.TabHeaderText} — DocuLife"
            : "DocuLife — Offline Docs Editor";

        UpdateStatusFromActiveTab();
        UpdateActionButtonsEnabled();
    }

    private void UpdateStatusFromActiveTab()
    {
        DocumentTabViewModel? active = ActiveTab;
        if (active is null)
        {
            StatusDocumentText.Text = "Home";
            StatusPageText.Text = "Page 1 of 1";
            StatusWordCountText.Text = "0 words";
            return;
        }

        StatusDocumentText.Text = active.FilePath ?? active.OriginalImportPath ?? active.DisplayName;
        StatusPageText.Text = $"Page {active.Metrics.CurrentPage} of {active.Metrics.PageCount}";
        StatusWordCountText.Text = $"{active.Metrics.WordCount:N0} words";
        Title = $"{active.TabHeaderText} — DocuLife";
    }

    private void UpdateActionButtonsEnabled()
    {
        bool hasActiveDoc = ActiveTab is not null;
        bool canEdit = _trialService.GetStatus().CanEdit;

        SaveDocButton.IsEnabled = hasActiveDoc && canEdit;
        SaveAsButton.IsEnabled = hasActiveDoc && canEdit;
        UndoButton.IsEnabled = hasActiveDoc && canEdit;
        RedoButton.IsEnabled = hasActiveDoc && canEdit;
        FindReplaceButton.IsEnabled = hasActiveDoc;
        VersionHistoryButton.IsEnabled = hasActiveDoc && ActiveTab?.FilePath is not null;
        PrintButton.IsEnabled = hasActiveDoc;
        ExportPdfButton.IsEnabled = hasActiveDoc;
        ExportMenuButton.IsEnabled = hasActiveDoc;
        ReplaceCurrentButton.IsEnabled = hasActiveDoc && canEdit;
        ReplaceAllButton.IsEnabled = hasActiveDoc && canEdit;
        ZoomInButton.IsEnabled = hasActiveDoc;
        ZoomOutButton.IsEnabled = hasActiveDoc;
        ZoomFitButton.IsEnabled = hasActiveDoc;
        ZoomSelector.IsEnabled = hasActiveDoc;
    }

    private void UpdateTrialUi()
    {
        TrialStatus status = _trialService.GetStatus();
        TrialBanner.Visibility = status.CanEdit ? Visibility.Collapsed : Visibility.Visible;

        StatusTrialText.Text = status.State switch
        {
            TrialState.Licensed => "Licensed",
            TrialState.ExpiredReadOnly => "Trial Expired (Read-Only)",
            _ => $"Trial: {status.DaysRemaining} day(s) left"
        };

        foreach (DocumentTabViewModel tab in _openTabs)
        {
            tab.IsReadOnly = !status.CanEdit;
            _ = tab.Engine.SetReadOnlyAsync(!status.CanEdit);
        }

        UpdateActionButtonsEnabled();
    }

    private void RefreshHomeLists()
    {
        string query = HomeSearchBox.Text.Trim();
        IReadOnlyList<DocumentRecord> recent = string.IsNullOrWhiteSpace(query)
            ? _documentIndex.GetRecent(25)
            : _documentIndex.Search(query);

        var recentItems = recent.Select(r => new HomeDocumentItem(r)).ToList();
        RecentFilesList.ItemsSource = recentItems;
        RecentEmptyText.Visibility = recentItems.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

        IReadOnlyList<DocumentRecord> favorites = _documentIndex.GetFavorites();
        if (!string.IsNullOrWhiteSpace(query))
        {
            favorites = favorites
                .Where(f => f.LocalPath.Contains(query, StringComparison.OrdinalIgnoreCase))
                .ToList();
        }

        var favoriteItems = favorites.Select(r => new HomeDocumentItem(r)).ToList();
        FavoritesList.ItemsSource = favoriteItems;
        FavoritesEmptyText.Visibility = favoriteItems.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void ShowNotification(string message, string? actionLabel = null, string? actionUrl = null)
    {
        NotificationBannerText.Text = message;
        _pendingNotificationUrl = actionUrl;

        if (!string.IsNullOrWhiteSpace(actionLabel) && !string.IsNullOrWhiteSpace(actionUrl))
        {
            NotificationActionButton.Content = actionLabel;
            NotificationActionButton.Visibility = Visibility.Visible;
        }
        else
        {
            NotificationActionButton.Visibility = Visibility.Collapsed;
        }

        NotificationBanner.Visibility = Visibility.Visible;
    }

    private void SetToggleChecked(ToggleButton button, bool isChecked)
    {
        if (button.IsChecked == isChecked)
        {
            return;
        }

        bool prev = _suppressToggleHandlers;
        _suppressToggleHandlers = true;
        try
        {
            button.IsChecked = isChecked;
        }
        finally
        {
            _suppressToggleHandlers = prev;
        }
    }

    private void SetSplitView(bool enabled)
    {
        SetToggleChecked(SplitViewButton, enabled);
        if (_isSplitView == enabled)
        {
            return;
        }

        _isSplitView = enabled;

        if (enabled && _isHomeActive && _openTabs.Count > 0)
        {
            _isHomeActive = false;
        }

        if (!enabled)
        {
            _focusedPane = WorkspacePane.Left;
        }

        UpdateWorkspaceLayout();
    }

    private void ToggleMiniWindow() => SetMiniWindow(!_isMiniWindow);

    private void SetMiniWindow(bool enabled)
    {
        SetToggleChecked(MiniWindowButton, enabled);
        if (_isMiniWindow == enabled)
        {
            return;
        }

        if (enabled)
        {
            if (_isFullScreen)
            {
                SetFullScreen(false);
            }

            _miniSavedBounds = new Rect(Left, Top, Width, Height);
            _miniSavedStyle = WindowStyle;
            _miniSavedState = WindowState;

            _isMiniWindow = true;
            WindowState = WindowState.Normal;
            WindowStyle = WindowStyle.ToolWindow;
            Width = 440;
            Height = 560;
            Topmost = true;
        }
        else
        {
            _isMiniWindow = false;
            WindowStyle = _miniSavedStyle;
            Left = _miniSavedBounds.Left;
            Top = _miniSavedBounds.Top;
            Width = _miniSavedBounds.Width;
            Height = _miniSavedBounds.Height;
            WindowState = _miniSavedState;
            Topmost = _isKeepOnTop;
        }
    }

    private void SetKeepOnTop(bool enabled)
    {
        SetToggleChecked(KeepOnTopButton, enabled);
        if (_isKeepOnTop == enabled)
        {
            return;
        }

        _isKeepOnTop = enabled;
        Topmost = _isKeepOnTop || _isMiniWindow;
    }

    private void ToggleFocusMode()
    {
        SetFocusMode(!_isFocusMode);
    }

    private void SetFocusMode(bool enabled)
    {
        SetToggleChecked(FocusModeButton, enabled);
        if (_isFocusMode == enabled)
        {
            return;
        }

        _isFocusMode = enabled;
        TopChrome.Visibility = enabled ? Visibility.Collapsed : Visibility.Visible;
        StatusBar.Visibility = enabled ? Visibility.Collapsed : Visibility.Visible;
        ExitFocusModeButton.Visibility = enabled ? Visibility.Visible : Visibility.Collapsed;
        ExportsSidePanel.Visibility = !enabled && _isExportsPanelOpen ? Visibility.Visible : Visibility.Collapsed;
    }

    private void SetExportsPanelOpen(bool open)
    {
        SetToggleChecked(ExportsPanelToggleButton, open);
        _isExportsPanelOpen = open;
        if (open)
        {
            ExportsSidePanel.Refresh(_exportHistoryStore);
        }

        ExportsSidePanel.Visibility = open && !_isFocusMode ? Visibility.Visible : Visibility.Collapsed;
    }

    private void ToggleFullScreen() => SetFullScreen(!_isFullScreen);

    private void SetFullScreen(bool enabled)
    {
        SetToggleChecked(FullScreenButton, enabled);
        if (_isFullScreen == enabled)
        {
            return;
        }

        if (enabled)
        {
            if (_isMiniWindow)
            {
                SetMiniWindow(false);
            }

            _fullSavedBounds = new Rect(Left, Top, Width, Height);
            _fullSavedStyle = WindowStyle;
            _fullSavedState = WindowState;
            _fullSavedResizeMode = ResizeMode;

            _isFullScreen = true;
            WindowState = WindowState.Normal;
            WindowStyle = WindowStyle.None;
            ResizeMode = ResizeMode.NoResize;
            WindowState = WindowState.Maximized;
        }
        else
        {
            _isFullScreen = false;
            ResizeMode = _fullSavedResizeMode;
            WindowStyle = _fullSavedStyle;
            WindowState = _fullSavedState;
            if (_fullSavedState == WindowState.Normal)
            {
                Left = _fullSavedBounds.Left;
                Top = _fullSavedBounds.Top;
                Width = _fullSavedBounds.Width;
                Height = _fullSavedBounds.Height;
            }
        }
    }

    private void ApplyTheme(AppThemePreference theme, bool persist)
    {
        _currentTheme = theme;
        MicaHelper.ApplyApplicationTheme(theme);
        MicaHelper.ApplyWindowBackdrop(this, theme);
        SelectThemeInCombo(theme);

        string colorMode = MicaHelper.ToWebColorMode(theme);
        foreach (DocumentTabViewModel tab in _openTabs)
        {
            _ = tab.Engine.SetThemeAsync(colorMode);
        }

        if (persist)
        {
            AppSettings latest = _settingsStore.Load();
            _settings = latest with { Theme = theme };
            _settingsStore.Save(_settings);
        }
    }

    private void SelectThemeInCombo(AppThemePreference theme)
    {
        _suppressUiSelectionEvents = true;
        try
        {
            string tag = theme.ToString();
            foreach (object item in ThemeSelector.Items)
            {
                if (item is ComboBoxItem cbi &&
                    string.Equals(cbi.Tag as string, tag, StringComparison.OrdinalIgnoreCase))
                {
                    ThemeSelector.SelectedItem = cbi;
                    return;
                }
            }
        }
        finally
        {
            _suppressUiSelectionEvents = false;
        }
    }

    private void OpenFindBar(bool focusReplace)
    {
        if (ActiveTab is null)
        {
            return;
        }

        FindReplaceBar.Visibility = Visibility.Visible;
        if (focusReplace)
        {
            ReplaceTextBox.Focus();
            ReplaceTextBox.SelectAll();
        }
        else
        {
            FindTextBox.Focus();
            FindTextBox.SelectAll();
        }
    }

    private void CloseFindBar()
    {
        FindReplaceBar.Visibility = Visibility.Collapsed;
        if (ActiveTab is { } active)
        {
            _ = active.Engine.FocusAsync();
        }
    }

    private async Task ExecuteFindAsync()
    {
        if (ActiveTab is not { } active)
        {
            return;
        }

        string query = FindTextBox.Text;
        _lastFindQuery = query;
        FindResult result = await active.Engine.FindAsync(
            query,
            FindMatchCaseToggle.IsChecked == true,
            FindWholeWordToggle.IsChecked == true);

        _lastFindMatchCount = result.MatchCount;
        _lastFindActiveIndex = result.ActiveIndex;
        UpdateFindCountLabel();
    }

    private async Task NavigateFindAsync(int delta)
    {
        if (ActiveTab is not { } active)
        {
            return;
        }

        string query = FindTextBox.Text;
        if (string.IsNullOrEmpty(query))
        {
            return;
        }

        if (!string.Equals(query, _lastFindQuery, StringComparison.Ordinal) || _lastFindMatchCount == 0)
        {
            await ExecuteFindAsync();
            return;
        }

        int nextIndex = _lastFindActiveIndex + delta;
        _lastFindActiveIndex = await active.Engine.NavigateMatchAsync(nextIndex);
        UpdateFindCountLabel();
    }

    private void UpdateFindCountLabel()
    {
        if (_lastFindMatchCount <= 0 || _lastFindActiveIndex < 0)
        {
            FindMatchCountText.Text = "0 matches";
        }
        else
        {
            FindMatchCountText.Text = $"{_lastFindActiveIndex + 1} of {_lastFindMatchCount}";
        }
    }

    private async Task AdjustZoomStepAsync(int direction)
    {
        if (ActiveTab is not { } active)
        {
            return;
        }

        int current = (int)Math.Round(active.Metrics.ZoomPercent);
        int target;
        if (direction > 0)
        {
            target = ZoomSteps.FirstOrDefault(z => z > current);
            if (target == 0) target = ZoomSteps[^1];
        }
        else
        {
            target = ZoomSteps.LastOrDefault(z => z < current);
            if (target == 0) target = ZoomSteps[0];
        }

        await active.Engine.SetZoomAsync(target);
        SelectZoomValueInCombo(target.ToString());
    }

    private void SelectZoomValueInCombo(string tag)
    {
        _suppressUiSelectionEvents = true;
        try
        {
            foreach (object item in ZoomSelector.Items)
            {
                if (item is ComboBoxItem cbi &&
                    string.Equals(cbi.Tag as string, tag, StringComparison.OrdinalIgnoreCase))
                {
                    ZoomSelector.SelectedItem = cbi;
                    return;
                }
            }
        }
        finally
        {
            _suppressUiSelectionEvents = false;
        }
    }

    private string GetNextUntitledFileName()
    {
        var usedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (DocumentTabViewModel t in _openTabs)
        {
            usedNames.Add(t.DisplayName);
            if (!string.IsNullOrWhiteSpace(t.FilePath))
            {
                usedNames.Add(Path.GetFileName(t.FilePath));
            }
            if (!string.IsNullOrWhiteSpace(t.SuggestedSavePath))
            {
                usedNames.Add(Path.GetFileName(t.SuggestedSavePath));
            }
        }

        int index = 1;
        while (true)
        {
            string candidate = index == 1 ? "Untitled.docx" : $"Untitled {index}.docx";
            if (!usedNames.Contains(candidate))
            {
                return candidate;
            }
            index++;
        }
    }

    private async Task RunAutosaveRecoveryAsync()
    {
        if (_isClosingInProgress || _allowClose || _isBenchmarkMode)
        {
            return;
        }

        await _autosaveLock.WaitAsync();
        try
        {
            if (_isClosingInProgress || _allowClose || _isBenchmarkMode)
            {
                return;
            }

            foreach (DocumentTabViewModel tab in _openTabs.ToList())
            {
                if (_isClosingInProgress || _allowClose)
                {
                    return;
                }

                if (!tab.IsDirty || tab.IsReadOnly)
                {
                    continue;
                }

                try
                {
                    byte[] bytes = await tab.Engine.SaveAsync();
                    if (_isClosingInProgress || _allowClose)
                    {
                        return;
                    }

                    await _recoveryStore.SaveRecoveryAsync(tab.TabId, tab.FilePath, tab.DisplayName, bytes);
                    tab.HasRecoveryData = true;
                    _tabsWithRecovery.Add(tab.TabId);
                }
                catch (Exception ex)
                {
                    Log.Warning(ex, "Autosave recovery failed for tab {TabId}", tab.TabId);
                }
            }
        }
        finally
        {
            _autosaveLock.Release();
        }
    }

    private void SetFocusedPaneForEngine(WebView2DocumentEngine engine)
    {
        if (_isSplitView && _rightPaneTab?.Engine == engine)
        {
            if (_focusedPane != WorkspacePane.Right)
            {
                _focusedPane = WorkspacePane.Right;
                UpdateWorkspaceLayout();
            }
        }
        else if (_focusedPane != WorkspacePane.Left)
        {
            _focusedPane = WorkspacePane.Left;
            UpdateWorkspaceLayout();
        }
    }

    private void OnEngineHostShortcutRequested(object? sender, HostShortcutEventArgs e)
    {
        Dispatcher.InvokeAsync(async () => await HandleShortcutAsync(e.Key, e.Ctrl, e.Shift, e.Alt));
    }

    private void OnEngineOpenFailed(object? sender, string message)
    {
        Dispatcher.InvokeAsync(() => ShowNotification($"Document open error: {message}"));
    }

    private void OnEngineMetricsChanged(object? sender, DocumentMetrics metrics)
    {
        if (sender is WebView2DocumentEngine engine && ActiveTab?.Engine == engine)
        {
            Dispatcher.InvokeAsync(UpdateStatusFromActiveTab);
        }
    }

    private void OnEngineDirtyChanged(object? sender, bool isDirty)
    {
        Dispatcher.InvokeAsync(() =>
        {
            if (ActiveTab is not null)
            {
                Title = $"{ActiveTab.TabHeaderText} — DocuLife";
            }
        });
    }

    private async void OnWindowPreviewKeyDown(object sender, KeyEventArgs e)
    {
        Key key = e.Key == Key.System ? e.SystemKey : e.Key;
        ModifierKeys mods = Keyboard.Modifiers;
        bool ctrl = mods.HasFlag(ModifierKeys.Control);
        bool shift = mods.HasFlag(ModifierKeys.Shift);
        bool alt = mods.HasFlag(ModifierKeys.Alt);

        string? keyName = key switch
        {
            Key.F11 when !ctrl && !shift && !alt => "F11",
            Key.Escape when !ctrl && !shift && !alt => "Escape",
            Key.N when ctrl && !shift && !alt => "N",
            Key.O when ctrl && !shift && !alt => "O",
            Key.S when ctrl && !alt => "S",
            Key.W when ctrl && !shift && !alt => "W",
            Key.F when ctrl && !alt => "F",
            Key.H when ctrl && !shift && !alt => "H",
            Key.P when ctrl && !shift && !alt => "P",
            Key.OemBackslash or Key.Oem5 when ctrl && !shift && !alt => "\\",
            Key.M when ctrl && shift && !alt => "M",
            Key.OemPlus or Key.Add when ctrl && !alt => "+",
            Key.OemMinus or Key.Subtract when ctrl && !alt => "-",
            Key.D0 or Key.NumPad0 when ctrl && !shift && !alt => "0",
            _ => null
        };

        if (keyName is not null)
        {
            e.Handled = true;
            await HandleShortcutAsync(keyName, ctrl, shift, alt);
        }
    }

    private async Task HandleShortcutAsync(string key, bool ctrl, bool shift, bool alt)
    {
        if (alt)
        {
            return;
        }

        if (!ctrl && !shift && string.Equals(key, "F11", StringComparison.OrdinalIgnoreCase))
        {
            ToggleFullScreen();
            return;
        }

        if (!ctrl && !shift && string.Equals(key, "Escape", StringComparison.OrdinalIgnoreCase))
        {
            if (FindReplaceBar.Visibility == Visibility.Visible)
            {
                CloseFindBar();
                return;
            }

            if (_isFocusMode)
            {
                SetFocusMode(false);
                return;
            }

            return;
        }

        if (!ctrl)
        {
            return;
        }

        switch (key.ToUpperInvariant())
        {
            case "N" when !shift:
                await CreateBlankDocumentAsync();
                break;

            case "O" when !shift:
                await PromptOpenFileAsync();
                break;

            case "S":
                await SaveTabAsync(ActiveTab, forceSaveAs: shift);
                break;

            case "W" when !shift:
                if (!_isHomeActive && ActiveTab is not null)
                {
                    await CloseTabAsync(ActiveTab);
                }
                break;

            case "F" when shift:
                ToggleFocusMode();
                break;

            case "F" when !shift:
                OpenFindBar(focusReplace: false);
                break;

            case "H" when !shift:
                OpenFindBar(focusReplace: true);
                break;

            case "P" when !shift:
                if (ActiveTab is { } printTab)
                {
                    await printTab.Engine.PrintAsync();
                }
                break;

            case "\\" when !shift:
                SetSplitView(!_isSplitView);
                break;

            case "M" when shift:
                ToggleMiniWindow();
                break;

            case "+":
                await AdjustZoomStepAsync(+1);
                break;

            case "-":
                await AdjustZoomStepAsync(-1);
                break;

            case "0" when !shift:
                if (ActiveTab is { } zoomTab)
                {
                    await zoomTab.Engine.SetZoomAsync(100);
                    SelectZoomValueInCombo("100");
                }
                break;
        }
    }

    private async Task PromptOpenFileAsync()
    {
        var dialog = new OpenFileDialog
        {
            Title = "Open Document",
            Filter = "Supported Documents (*.docx;*.rtf;*.txt;*.md;*.gdoc)|*.docx;*.rtf;*.txt;*.md;*.gdoc|Word Documents (*.docx)|*.docx|Rich Text (*.rtf)|*.rtf|Text & Markdown (*.txt;*.md)|*.txt;*.md|Google Doc Links (*.gdoc)|*.gdoc|All Files (*.*)|*.*"
        };

        if (dialog.ShowDialog(this) == true)
        {
            await OpenFilePathAsync(dialog.FileName);
        }
    }

    private async void OnHomeClick(object sender, RoutedEventArgs e)
    {
        _isHomeActive = true;
        RefreshHomeLists();
        UpdateWorkspaceLayout();
        await Task.CompletedTask;
    }

    private async void OnNewDocumentClick(object sender, RoutedEventArgs e) => await CreateBlankDocumentAsync();

    private async void OnRightPaneNewDocClick(object sender, RoutedEventArgs e)
    {
        _focusedPane = WorkspacePane.Right;
        await CreateBlankDocumentAsync();
    }

    private async void OnOpenDocumentClick(object sender, RoutedEventArgs e) => await PromptOpenFileAsync();

    private async void OnSaveDocumentClick(object sender, RoutedEventArgs e) =>
        await SaveTabAsync(ActiveTab, forceSaveAs: false);

    private async void OnSaveAsDocumentClick(object sender, RoutedEventArgs e) =>
        await SaveTabAsync(ActiveTab, forceSaveAs: true);

    private async void OnUndoClick(object sender, RoutedEventArgs e)
    {
        if (ActiveTab is { } active && _trialService.GetStatus().CanEdit)
        {
            await active.Engine.UndoAsync();
        }
    }

    private async void OnRedoClick(object sender, RoutedEventArgs e)
    {
        if (ActiveTab is { } active && _trialService.GetStatus().CanEdit)
        {
            await active.Engine.RedoAsync();
        }
    }

    private void OnToggleFindReplaceClick(object sender, RoutedEventArgs e)
    {
        if (FindReplaceBar.Visibility == Visibility.Visible)
        {
            CloseFindBar();
        }
        else
        {
            OpenFindBar(focusReplace: false);
        }
    }

    private async void OnVersionHistoryClick(object sender, RoutedEventArgs e)
    {
        if (ActiveTab is not { FilePath: not null } active)
        {
            ShowNotification("Save the document first to view its local version history.");
            return;
        }

        bool canEdit = _trialService.GetStatus().CanEdit;
        IReadOnlyList<DocumentVersionInfo> versions = _versionHistoryStore.GetVersions(active.FilePath);
        var dialog = new VersionHistoryDialog(active.FilePath, versions, _currentTheme, canEdit) { Owner = this };
        if (dialog.ShowDialog() == true && dialog.SelectedVersion is { } selected)
        {
            if (!_trialService.GetStatus().CanEdit)
            {
                ShowNotification("Trial expired — restoring versions is disabled in read-only mode.");
                return;
            }

            if (active.IsDirty)
            {
                MessageBoxResult confirm = MessageBox.Show(
                    this,
                    $"Discard unsaved changes to '{active.DisplayName}' and restore version from {selected.CreatedUtc.ToLocalTime():g}?",
                    "Discard Unsaved Changes?",
                    MessageBoxButton.YesNo,
                    MessageBoxImage.Warning);

                if (confirm != MessageBoxResult.Yes)
                {
                    return;
                }
            }

            try
            {
                await _versionHistoryStore.RestoreVersionAsync(active.FilePath, selected.VersionId);
                byte[] restoredBytes = await File.ReadAllBytesAsync(active.FilePath);
                await active.Engine.LoadAsync(restoredBytes, active.DisplayName);
                active.Engine.MarkClean();
                await _recoveryStore.ClearRecoveryAsync(active.TabId);
                _tabsWithRecovery.Remove(active.TabId);
                ShowNotification($"Restored version from {selected.CreatedUtc.ToLocalTime():g} (previous copy saved as PreRestore).");
            }
            catch (Exception ex)
            {
                Log.Error(ex, "Failed to restore version {VersionId}", selected.VersionId);
                ShowNotification($"Restore failed: {ex.Message}");
            }
        }
    }

    private async void OnPrintClick(object sender, RoutedEventArgs e)
    {
        if (ActiveTab is { } active)
        {
            await active.Engine.PrintAsync();
        }
    }

    private void OnExportMenuClick(object sender, RoutedEventArgs e)
    {
        if (ExportMenuButton.ContextMenu is { } menu)
        {
            menu.PlacementTarget = ExportMenuButton;
            menu.IsOpen = true;
        }
    }

    private async void OnExportDocxMenuClick(object sender, RoutedEventArgs e) =>
        await ExportActiveDocumentAsync(ExportFormat.Docx);

    private async void OnExportPdfClick(object sender, RoutedEventArgs e) =>
        await ExportActiveDocumentAsync(ExportFormat.Pdf);

    private async void OnExportTxtMenuClick(object sender, RoutedEventArgs e) =>
        await ExportActiveDocumentAsync(ExportFormat.Txt);

    private async void OnExportMarkdownMenuClick(object sender, RoutedEventArgs e) =>
        await ExportActiveDocumentAsync(ExportFormat.Markdown);

    private async void OnExportHtmlMenuClick(object sender, RoutedEventArgs e) =>
        await ExportActiveDocumentAsync(ExportFormat.Html);

    private void OnExportsPanelChecked(object sender, RoutedEventArgs e)
    {
        if (!_suppressToggleHandlers)
        {
            SetExportsPanelOpen(true);
        }
    }

    private void OnExportsPanelUnchecked(object sender, RoutedEventArgs e)
    {
        if (!_suppressToggleHandlers)
        {
            SetExportsPanelOpen(false);
        }
    }

    private void OnExportsPanelCloseRequested(object? sender, EventArgs e) => SetExportsPanelOpen(false);

    public async Task ExportActiveDocumentAsync(ExportFormat format)
    {
        if (ActiveTab is not { } active)
        {
            return;
        }

        if (!_trialService.GetStatus().CanExport)
        {
            ShowNotification("Exporting is currently disabled.");
            return;
        }

        string ext = format.GetDefaultExtension();
        string defaultName = Path.ChangeExtension(active.DisplayName, ext);
        string filter = format switch
        {
            ExportFormat.Docx => "Word Document (*.docx)|*.docx",
            ExportFormat.Pdf => "PDF Document (*.pdf)|*.pdf",
            ExportFormat.Txt => "Plain Text (*.txt)|*.txt",
            ExportFormat.Markdown => "Markdown (*.md)|*.md",
            ExportFormat.Html => "HTML Document (*.html)|*.html",
            _ => "All Files (*.*)|*.*"
        };

        var dialog = new SaveFileDialog
        {
            Title = "Export Document",
            Filter = filter,
            DefaultExt = ext,
            AddExtension = true,
            FileName = defaultName
        };

        string? initialDir = !string.IsNullOrWhiteSpace(_settings.DefaultExportDirectory) &&
                             Directory.Exists(_settings.DefaultExportDirectory)
            ? _settings.DefaultExportDirectory
            : Path.GetDirectoryName(active.FilePath ?? active.OriginalImportPath);

        if (!string.IsNullOrWhiteSpace(initialDir) && Directory.Exists(initialDir))
        {
            dialog.InitialDirectory = initialDir;
        }

        if (dialog.ShowDialog(this) != true)
        {
            return;
        }

        try
        {
            byte[] docxBytes = await active.Engine.SaveAsync();
            DocumentMetrics metrics = await active.Engine.GetMetricsAsync();

            var request = new ExportRequest(
                DocxBytes: docxBytes,
                SourcePath: active.FilePath ?? active.OriginalImportPath,
                OutputPath: dialog.FileName,
                Format: format,
                KnownPageCount: metrics.PageCount,
                PdfExportCallback: (pdfPath, ct) => active.Engine.ExportPdfAsync(pdfPath, ct));

            ExportRecord record = await _documentExporter.ExportAsync(request);
            ExportsSidePanel.Refresh(_exportHistoryStore);
            SetExportsPanelOpen(true);
            ShowNotification($"Exported '{record.FileName}' ({record.Format}).");
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Export ({Format}) failed for {Path}", format, dialog.FileName);
            ExportsSidePanel.Refresh(_exportHistoryStore);
            ShowNotification($"Export failed: {ex.Message}");
        }
    }

    private void OnHomeTabChecked(object sender, RoutedEventArgs e)
    {
        if (_suppressToggleHandlers)
        {
            return;
        }

        _isHomeActive = true;
        RefreshHomeLists();
        UpdateWorkspaceLayout();
    }

    private void OnHomeTabUnchecked(object sender, RoutedEventArgs e)
    {
        if (_suppressToggleHandlers)
        {
            return;
        }

        if (_openTabs.Count > 0)
        {
            _isHomeActive = false;
            UpdateWorkspaceLayout();
        }
        else
        {
            SetToggleChecked(HomeTabButton, true);
        }
    }

    private void OnSplitViewChecked(object sender, RoutedEventArgs e)
    {
        if (!_suppressToggleHandlers)
        {
            SetSplitView(true);
        }
    }

    private void OnSplitViewUnchecked(object sender, RoutedEventArgs e)
    {
        if (!_suppressToggleHandlers)
        {
            SetSplitView(false);
        }
    }

    private void OnMiniWindowChecked(object sender, RoutedEventArgs e)
    {
        if (!_suppressToggleHandlers)
        {
            SetMiniWindow(true);
        }
    }

    private void OnMiniWindowUnchecked(object sender, RoutedEventArgs e)
    {
        if (!_suppressToggleHandlers)
        {
            SetMiniWindow(false);
        }
    }

    private void OnKeepOnTopChecked(object sender, RoutedEventArgs e)
    {
        if (!_suppressToggleHandlers)
        {
            SetKeepOnTop(true);
        }
    }

    private void OnKeepOnTopUnchecked(object sender, RoutedEventArgs e)
    {
        if (!_suppressToggleHandlers)
        {
            SetKeepOnTop(false);
        }
    }

    private void OnFocusModeChecked(object sender, RoutedEventArgs e)
    {
        if (!_suppressToggleHandlers)
        {
            SetFocusMode(true);
        }
    }

    private void OnFocusModeUnchecked(object sender, RoutedEventArgs e)
    {
        if (!_suppressToggleHandlers)
        {
            SetFocusMode(false);
        }
    }

    private void OnFullScreenChecked(object sender, RoutedEventArgs e)
    {
        if (!_suppressToggleHandlers)
        {
            SetFullScreen(true);
        }
    }

    private void OnFullScreenUnchecked(object sender, RoutedEventArgs e)
    {
        if (!_suppressToggleHandlers)
        {
            SetFullScreen(false);
        }
    }

    private void OnToggleFocusModeClick(object sender, RoutedEventArgs e) => ToggleFocusMode();

    private void OnThemeSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressUiSelectionEvents)
        {
            return;
        }

        if (ThemeSelector.SelectedItem is ComboBoxItem cbi &&
            cbi.Tag is string tag &&
            Enum.TryParse(tag, ignoreCase: true, out AppThemePreference pref))
        {
            ApplyTheme(pref, persist: true);
        }
    }

    private void OnOpenSettingsClick(object sender, RoutedEventArgs e)
    {
        var dialog = new SettingsDialog(_settingsStore, _trialService, _fileAssociationService)
        {
            Owner = this
        };

        bool? result = dialog.ShowDialog();
        if (result == true && dialog.UpdatedSettings is { } updated)
        {
            _settings = updated;
            _autosaveTimer.Interval = TimeSpan.FromSeconds(Math.Clamp(updated.AutosaveIntervalSeconds, 5, 3600));
            ApplyTheme(updated.Theme, persist: false);
        }
        else
        {
            _settings = _settingsStore.Load();
        }

        if (dialog.LicenseChanged || result == true)
        {
            UpdateTrialUi();
        }
    }

    private void OnTabSelectClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: DocumentTabViewModel tab })
        {
            ActivateTab(tab);
        }
    }

    private async void OnTabCloseClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: DocumentTabViewModel tab })
        {
            await CloseTabAsync(tab);
        }
    }

    private void OnLeftPaneSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressUiSelectionEvents)
        {
            return;
        }

        if (LeftPaneSelector.SelectedItem is DocumentTabViewModel tab)
        {
            if (_rightPaneTab == tab)
            {
                _rightPaneTab = _leftPaneTab;
            }

            _leftPaneTab = tab;
            _focusedPane = WorkspacePane.Left;
            UpdateWorkspaceLayout();
        }
    }

    private void OnRightPaneSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressUiSelectionEvents)
        {
            return;
        }

        if (RightPaneSelector.SelectedItem is DocumentTabViewModel tab)
        {
            if (_leftPaneTab == tab)
            {
                _leftPaneTab = _rightPaneTab ?? _openTabs.FirstOrDefault(t => t != tab);
            }

            _rightPaneTab = tab;
            _focusedPane = WorkspacePane.Right;
            UpdateWorkspaceLayout();
        }
    }

    private void OnLeftPaneGotFocus(object sender, RoutedEventArgs e)
    {
        if (_focusedPane != WorkspacePane.Left)
        {
            _focusedPane = WorkspacePane.Left;
            UpdateWorkspaceLayout();
        }
    }

    private void OnRightPaneGotFocus(object sender, RoutedEventArgs e)
    {
        if (_focusedPane != WorkspacePane.Right)
        {
            _focusedPane = WorkspacePane.Right;
            UpdateWorkspaceLayout();
        }
    }

    private void OnHomeSearchTextChanged(object sender, TextChangedEventArgs e) => RefreshHomeLists();

    private async void OnHomeOpenItemClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: HomeDocumentItem item })
        {
            await OpenFilePathAsync(item.LocalPath);
        }
    }

    private void OnToggleFavoriteItemClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: HomeDocumentItem item })
        {
            bool next = !item.IsFavorite;
            _documentIndex.SetFavorite(item.LocalPath, next);
            foreach (DocumentTabViewModel tab in _openTabs)
            {
                if (string.Equals(tab.FilePath, item.LocalPath, StringComparison.OrdinalIgnoreCase))
                {
                    tab.IsFavorite = next;
                }
            }

            RefreshHomeLists();
        }
    }

    private void OnRemoveRecentItemClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: HomeDocumentItem item })
        {
            _documentIndex.Remove(item.LocalPath);
            RefreshHomeLists();
        }
    }

    private void OnNotificationActionClick(object sender, RoutedEventArgs e)
    {
        if (!string.IsNullOrWhiteSpace(_pendingNotificationUrl))
        {
            try
            {
                Process.Start(new ProcessStartInfo(_pendingNotificationUrl) { UseShellExecute = true });
            }
            catch (Exception ex)
            {
                Log.Warning(ex, "Failed to open URL {Url}", _pendingNotificationUrl);
            }
        }
    }

    private void OnDismissNotificationClick(object sender, RoutedEventArgs e)
    {
        NotificationBanner.Visibility = Visibility.Collapsed;
        _pendingNotificationUrl = null;
    }

    private async void OnFindTextBoxKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            if (Keyboard.Modifiers.HasFlag(ModifierKeys.Shift))
            {
                await NavigateFindAsync(-1);
            }
            else if (string.Equals(FindTextBox.Text, _lastFindQuery, StringComparison.Ordinal) && _lastFindMatchCount > 0)
            {
                await NavigateFindAsync(+1);
            }
            else
            {
                await ExecuteFindAsync();
            }
        }
    }

    private async void OnFindExecuteClick(object sender, RoutedEventArgs e) => await ExecuteFindAsync();
    private async void OnFindPrevClick(object sender, RoutedEventArgs e) => await NavigateFindAsync(-1);
    private async void OnFindNextClick(object sender, RoutedEventArgs e) => await NavigateFindAsync(+1);

    private async void OnReplaceCurrentClick(object sender, RoutedEventArgs e)
    {
        if (ActiveTab is not { } active || !_trialService.GetStatus().CanEdit)
        {
            return;
        }

        string findText = FindTextBox.Text;
        if (string.IsNullOrEmpty(findText))
        {
            return;
        }

        int targetIndex = _lastFindActiveIndex >= 0 ? _lastFindActiveIndex : 0;
        FindResult res = await active.Engine.ReplaceCurrentAsync(
            findText,
            ReplaceTextBox.Text,
            targetIndex,
            FindMatchCaseToggle.IsChecked == true,
            FindWholeWordToggle.IsChecked == true);

        _lastFindQuery = findText;
        _lastFindMatchCount = res.MatchCount;
        _lastFindActiveIndex = res.ActiveIndex;
        UpdateFindCountLabel();
    }

    private async void OnReplaceAllClick(object sender, RoutedEventArgs e)
    {
        if (ActiveTab is not { } active || !_trialService.GetStatus().CanEdit)
        {
            return;
        }

        string findText = FindTextBox.Text;
        if (string.IsNullOrEmpty(findText))
        {
            return;
        }

        int replaced = await active.Engine.ReplaceAllAsync(
            findText,
            ReplaceTextBox.Text,
            FindMatchCaseToggle.IsChecked == true,
            FindWholeWordToggle.IsChecked == true);

        _lastFindMatchCount = 0;
        _lastFindActiveIndex = -1;
        FindMatchCountText.Text = $"{replaced} replaced";
    }

    private void OnCloseFindBarClick(object sender, RoutedEventArgs e) => CloseFindBar();

    private async void OnZoomOutClick(object sender, RoutedEventArgs e) => await AdjustZoomStepAsync(-1);
    private async void OnZoomInClick(object sender, RoutedEventArgs e) => await AdjustZoomStepAsync(+1);

    private async void OnZoomFitClick(object sender, RoutedEventArgs e)
    {
        if (ActiveTab is { } active)
        {
            await active.Engine.SetZoomModeAutoAsync();
            SelectZoomValueInCombo("auto");
        }
    }

    private async void OnZoomSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressUiSelectionEvents || ActiveTab is not { } active)
        {
            return;
        }

        if (ZoomSelector.SelectedItem is ComboBoxItem cbi && cbi.Tag is string tag)
        {
            if (string.Equals(tag, "auto", StringComparison.OrdinalIgnoreCase))
            {
                await active.Engine.SetZoomModeAutoAsync();
            }
            else if (double.TryParse(tag, out double pct))
            {
                await active.Engine.SetZoomAsync(pct);
            }
        }
    }

    private void OnWindowDragOver(object sender, DragEventArgs e)
    {
        if (e.Data.GetDataPresent(DataFormats.FileDrop) &&
            e.Data.GetData(DataFormats.FileDrop) is string[] files &&
            files.Any(f => SupportedDocumentFormats.IsSupportedOpenExtension(Path.GetExtension(f), includeGdoc: true)))
        {
            e.Effects = DragDropEffects.Copy;
        }
        else
        {
            e.Effects = DragDropEffects.None;
        }

        e.Handled = true;
    }

    private async void OnWindowDrop(object sender, DragEventArgs e)
    {
        if (!e.Data.GetDataPresent(DataFormats.FileDrop) ||
            e.Data.GetData(DataFormats.FileDrop) is not string[] files)
        {
            return;
        }

        foreach (string file in files)
        {
            await OpenFilePathAsync(file);
        }
    }

    private async void OnAutosaveTimerTick(object? sender, EventArgs e)
    {
        if (!_isBenchmarkMode && !_isClosingInProgress && !_allowClose)
        {
            await RunAutosaveRecoveryAsync();
        }
    }

    private async void OnWindowDeactivated(object? sender, EventArgs e)
    {
        if (!_isBenchmarkMode && !_isClosingInProgress && !_allowClose)
        {
            await RunAutosaveRecoveryAsync();
        }
    }

    private void OnWindowClosing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        if (_allowClose || _isBenchmarkMode)
        {
            _autosaveTimer.Stop();
            return;
        }

        if (_isClosingInProgress)
        {
            e.Cancel = true;
            return;
        }

        bool needsAsyncCleanup = _openTabs.Any(t => (t.IsDirty && !t.IsReadOnly) || t.HasRecoveryData) ||
                                 _tabsWithRecovery.Count > 0;
        if (!needsAsyncCleanup)
        {
            _autosaveTimer.Stop();
            SaveWindowStateToSettings();
            DisposeAllTabs();
            return;
        }

        e.Cancel = true;
        _ = HandleWindowClosingAsync();
    }

    private async Task HandleWindowClosingAsync()
    {
        _isClosingInProgress = true;
        _autosaveTimer.Stop();
        try
        {
            foreach (DocumentTabViewModel tab in _openTabs.ToList())
            {
                if (tab.IsDirty && !tab.IsReadOnly)
                {
                    ActivateTab(tab);
                    MessageBoxResult prompt = MessageBox.Show(
                        this,
                        $"Save changes to '{tab.DisplayName}' before exiting?",
                        "Unsaved Changes",
                        MessageBoxButton.YesNoCancel,
                        MessageBoxImage.Warning);

                    if (prompt == MessageBoxResult.Cancel)
                    {
                        _isClosingInProgress = false;
                        _autosaveTimer.Start();
                        return;
                    }

                    if (prompt == MessageBoxResult.Yes)
                    {
                        bool saved = await SaveTabAsync(tab, forceSaveAs: false);
                        if (!saved)
                        {
                            _isClosingInProgress = false;
                            _autosaveTimer.Start();
                            return;
                        }
                    }
                }
            }

            await _autosaveLock.WaitAsync();
            try
            {
                foreach (DocumentTabViewModel tab in _openTabs)
                {
                    await _recoveryStore.ClearRecoveryAsync(tab.TabId);
                }

                foreach (string tabId in _tabsWithRecovery.ToList())
                {
                    await _recoveryStore.ClearRecoveryAsync(tabId);
                }
                _tabsWithRecovery.Clear();
            }
            finally
            {
                _autosaveLock.Release();
            }

            SaveWindowStateToSettings();
            DisposeAllTabs();
            _allowClose = true;
            Close();
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Error during window closing cleanup");
            _isClosingInProgress = false;
            _autosaveTimer.Start();
        }
    }

    private void SaveWindowStateToSettings()
    {
        try
        {
            Rect bounds = WindowState == WindowState.Normal
                ? new Rect(Left, Top, Width, Height)
                : RestoreBounds;

            IReadOnlyList<string> openPaths = _settings.ReopenTabsOnStartup
                ? _openTabs
                    .Select(t => t.FilePath)
                    .Where(p => !string.IsNullOrWhiteSpace(p))
                    .Cast<string>()
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList()
                : [];

            AppSettings latest = _settingsStore.Load();
            _settings = latest with
            {
                Theme = _currentTheme,
                LastOpenTabPaths = openPaths,
                WindowLeft = double.IsFinite(bounds.Left) ? bounds.Left : latest.WindowLeft,
                WindowTop = double.IsFinite(bounds.Top) ? bounds.Top : latest.WindowTop,
                WindowWidth = double.IsFinite(bounds.Width) && bounds.Width >= 380 ? bounds.Width : latest.WindowWidth,
                WindowHeight = double.IsFinite(bounds.Height) && bounds.Height >= 320 ? bounds.Height : latest.WindowHeight,
                IsWindowMaximized = WindowState == WindowState.Maximized
            };
            _settingsStore.Save(_settings);
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Failed to persist window state");
        }
    }

    private void DisposeAllTabs()
    {
        foreach (DocumentTabViewModel tab in _openTabs)
        {
            PersistentTabHostGrid.Children.Remove(tab.Engine);
            tab.Dispose();
        }

        _openTabs.Clear();
    }
}
