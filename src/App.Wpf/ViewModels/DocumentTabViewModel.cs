using System.IO;
using DocuLife.App.Editor;
using DocuLife.Core.Storage;
using DocuLife.Editor;

namespace DocuLife.App.ViewModels;

public sealed class DocumentTabViewModel : ObservableObject, IDisposable
{
    private string? _filePath;
    private string? _originalImportPath;
    private string? _suggestedSavePath;
    private string _displayName;
    private bool _isDirty;
    private bool _isReadOnly;
    private bool _isFavorite;
    private bool _isActive;
    private bool _hasRecoveryData;
    private DocumentMetrics _metrics = new(1, 1, 100.0, 0);
    private FileSyncState _syncState = FileSyncState.LocalOnly;
    private bool _syncEnabled;
    private string? _driveFileId;
    private string? _accountEmail;
    private string? _driveFolderId;
    private string? _driveFolderName;
    private bool _isNativeGoogleDoc;
    private string? _lastSyncError;

    public DocumentTabViewModel(string tabId, string displayName, WebView2DocumentEngine engine)
    {
        TabId = tabId;
        _displayName = displayName;
        Engine = engine;
        Engine.DirtyChanged += OnEngineDirtyChanged;
        Engine.MetricsChanged += OnEngineMetricsChanged;
    }

    public string TabId { get; }
    public WebView2DocumentEngine Engine { get; }

    public string? FilePath
    {
        get => _filePath;
        set
        {
            if (SetProperty(ref _filePath, value))
            {
                OnPropertyChanged(nameof(ToolTipPath));
            }
        }
    }

    public string? OriginalImportPath
    {
        get => _originalImportPath;
        set
        {
            if (SetProperty(ref _originalImportPath, value))
            {
                OnPropertyChanged(nameof(ToolTipPath));
            }
        }
    }

    public string? SuggestedSavePath
    {
        get => _suggestedSavePath;
        set => SetProperty(ref _suggestedSavePath, value);
    }

    public string DisplayName
    {
        get => _displayName;
        set
        {
            if (SetProperty(ref _displayName, value))
            {
                OnPropertyChanged(nameof(TabHeaderText));
                OnPropertyChanged(nameof(CloseButtonAutomationName));
            }
        }
    }

    public bool IsDirty
    {
        get => _isDirty;
        set
        {
            if (SetProperty(ref _isDirty, value))
            {
                OnPropertyChanged(nameof(TabHeaderText));
            }
        }
    }

    public bool IsReadOnly
    {
        get => _isReadOnly;
        set => SetProperty(ref _isReadOnly, value);
    }

    public bool IsFavorite
    {
        get => _isFavorite;
        set => SetProperty(ref _isFavorite, value);
    }

    public bool IsActive
    {
        get => _isActive;
        set => SetProperty(ref _isActive, value);
    }

    public bool HasRecoveryData
    {
        get => _hasRecoveryData;
        set => SetProperty(ref _hasRecoveryData, value);
    }

    public DocumentMetrics Metrics
    {
        get => _metrics;
        set => SetProperty(ref _metrics, value);
    }

    public FileSyncState SyncState
    {
        get => _syncState;
        set
        {
            if (SetProperty(ref _syncState, value))
            {
                OnPropertyChanged(nameof(SyncStatusBadgeText));
                OnPropertyChanged(nameof(SyncStatusTooltip));
            }
        }
    }

    public bool SyncEnabled
    {
        get => _syncEnabled;
        set
        {
            if (SetProperty(ref _syncEnabled, value))
            {
                OnPropertyChanged(nameof(SyncStatusBadgeText));
                OnPropertyChanged(nameof(SyncStatusTooltip));
            }
        }
    }

    public string? DriveFileId
    {
        get => _driveFileId;
        set => SetProperty(ref _driveFileId, value);
    }

    public string? AccountEmail
    {
        get => _accountEmail;
        set
        {
            if (SetProperty(ref _accountEmail, value))
            {
                OnPropertyChanged(nameof(SyncStatusTooltip));
            }
        }
    }

    public string? DriveFolderId
    {
        get => _driveFolderId;
        set => SetProperty(ref _driveFolderId, value);
    }

    public string? DriveFolderName
    {
        get => _driveFolderName;
        set
        {
            if (SetProperty(ref _driveFolderName, value))
            {
                OnPropertyChanged(nameof(SyncStatusTooltip));
            }
        }
    }

    public bool IsNativeGoogleDoc
    {
        get => _isNativeGoogleDoc;
        set
        {
            if (SetProperty(ref _isNativeGoogleDoc, value))
            {
                OnPropertyChanged(nameof(SyncStatusBadgeText));
                OnPropertyChanged(nameof(SyncStatusTooltip));
            }
        }
    }

    public string? LastSyncError
    {
        get => _lastSyncError;
        set
        {
            if (SetProperty(ref _lastSyncError, value))
            {
                OnPropertyChanged(nameof(SyncStatusTooltip));
            }
        }
    }

    public string SyncStatusBadgeText
    {
        get
        {
            if (!SyncEnabled)
            {
                return "Local";
            }

            string stateLabel = SyncState switch
            {
                FileSyncState.Synced => "Synced",
                FileSyncState.Pending => "Pending",
                FileSyncState.Conflict => "Conflict",
                FileSyncState.Error => "Error",
                _ => "Local"
            };

            return IsNativeGoogleDoc ? $"GDoc · {stateLabel}" : stateLabel;
        }
    }

    public string SyncStatusTooltip
    {
        get
        {
            if (!SyncEnabled)
            {
                return "Local only (Google Drive sync off)";
            }

            string target = string.IsNullOrWhiteSpace(DriveFolderName) ? "My Drive" : DriveFolderName;
            string acct = string.IsNullOrWhiteSpace(AccountEmail) ? string.Empty : $" · {AccountEmail}";
            string err = string.IsNullOrWhiteSpace(LastSyncError) ? string.Empty : $" · Error: {LastSyncError}";
            return $"{SyncStatusBadgeText} ({target}{acct}){err}";
        }
    }

    public void ApplySyncRecord(DocumentRecord? record)
    {
        if (record is null)
        {
            SyncEnabled = false;
            SyncState = FileSyncState.LocalOnly;
            DriveFileId = null;
            AccountEmail = null;
            DriveFolderId = null;
            DriveFolderName = null;
            IsNativeGoogleDoc = false;
            LastSyncError = null;
            return;
        }

        IsFavorite = record.IsFavorite;
        SyncEnabled = record.SyncEnabled;
        SyncState = record.SyncState;
        DriveFileId = record.DriveFileId;
        AccountEmail = record.AccountEmail;
        DriveFolderId = record.DriveFolderId;
        DriveFolderName = record.DriveFolderName;
        IsNativeGoogleDoc = record.IsNativeGoogleDoc;
        LastSyncError = record.LastError;
    }

    public string TabHeaderText => IsDirty ? $"{DisplayName} *" : DisplayName;
    public string CloseButtonAutomationName => $"Close {DisplayName}";
    public string ToolTipPath => FilePath ?? OriginalImportPath ?? DisplayName;

    public string TabAutomationId => $"TabButton_{TabId}";
    public string CloseTabAutomationId => $"CloseTabButton_{TabId}";

    private void OnEngineDirtyChanged(object? sender, bool isDirty)
    {
        IsDirty = isDirty;
    }

    private void OnEngineMetricsChanged(object? sender, DocumentMetrics metrics)
    {
        Metrics = metrics;
    }

    public void Dispose()
    {
        Engine.DirtyChanged -= OnEngineDirtyChanged;
        Engine.MetricsChanged -= OnEngineMetricsChanged;
        Engine.Dispose();
    }

    public override string ToString() => TabHeaderText;
}

public sealed class HomeDocumentItem
{
    public HomeDocumentItem(DocumentRecord record)
    {
        Record = record;
        LocalPath = record.LocalPath;
        FileName = Path.GetFileName(record.LocalPath);
        DirectoryPath = Path.GetDirectoryName(record.LocalPath) ?? string.Empty;
        IsFavorite = record.IsFavorite;
        LastOpenedDisplay = record.LastOpenedUtc.ToLocalTime().ToString("g");
        FavoriteButtonLabel = record.IsFavorite ? "★" : "☆";
        FavoriteButtonName = record.IsFavorite
            ? $"Remove {FileName} from Favorites"
            : $"Add {FileName} to Favorites";
        SyncBadgeVisible = record.SyncEnabled;
        SyncBadgeText = !record.SyncEnabled
            ? string.Empty
            : record.SyncState switch
            {
                FileSyncState.Synced => "Synced",
                FileSyncState.Pending => "Pending",
                FileSyncState.Conflict => "Conflict",
                FileSyncState.Error => "Sync Error",
                _ => "Sync"
            };
    }

    public DocumentRecord Record { get; }
    public string LocalPath { get; }
    public string FileName { get; }
    public string DirectoryPath { get; }
    public bool IsFavorite { get; }
    public string LastOpenedDisplay { get; }
    public string FavoriteButtonLabel { get; }
    public string FavoriteButtonName { get; }
    public bool SyncBadgeVisible { get; }
    public string SyncBadgeText { get; }
}
