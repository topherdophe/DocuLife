using System.Collections.Concurrent;
using System.Security.Cryptography;
using DocuLife.Core.Storage;
using DocuLife.Sync.Auth;
using DocuLife.Sync.Drive;

namespace DocuLife.Sync.Engine;

public sealed class DocumentSyncedEventArgs : EventArgs
{
    public DocumentSyncedEventArgs(string localPath, string driveFileId, SyncAction action, string? conflictCopyPath = null)
    {
        LocalPath = localPath;
        DriveFileId = driveFileId;
        Action = action;
        ConflictCopyPath = conflictCopyPath;
    }

    public string LocalPath { get; }
    public string DriveFileId { get; }
    public SyncAction Action { get; }
    public string? ConflictCopyPath { get; }
}

public sealed class SyncConflictEventArgs : EventArgs
{
    public SyncConflictEventArgs(string localPath, string conflictCopyPath, string driveFileId)
    {
        LocalPath = localPath;
        ConflictCopyPath = conflictCopyPath;
        DriveFileId = driveFileId;
    }

    public string LocalPath { get; }
    public string ConflictCopyPath { get; }
    public string DriveFileId { get; }
}

public sealed class AccountReauthEventArgs : EventArgs
{
    public AccountReauthEventArgs(string accountEmail, string reason)
    {
        AccountEmail = accountEmail;
        Reason = reason;
    }

    public string AccountEmail { get; }
    public string Reason { get; }
}

public sealed class AdminBlockedEventArgs : EventArgs
{
    public AdminBlockedEventArgs(string accountEmail, string clientId, string message)
    {
        AccountEmail = accountEmail;
        ClientId = clientId;
        Message = message;
    }

    public string AccountEmail { get; }
    public string ClientId { get; }
    public string Message { get; }
}

public interface ISyncEngine
{
    event EventHandler<SyncConflictEventArgs>? ConflictDetected;
    event EventHandler<AccountReauthEventArgs>? AccountReauthRequired;
    event EventHandler<AdminBlockedEventArgs>? AdminBlocked;
    event EventHandler<DocumentSyncedEventArgs>? DocumentUpdatedFromRemote;
    event EventHandler<string>? SyncStateChanged;

    Task InitializeAsync(CancellationToken ct = default);

    Task EnableSyncAsync(
        string localPath,
        string accountEmail,
        string? folderId = null,
        string? folderName = null,
        CancellationToken ct = default);

    Task DisableSyncAsync(string localPath, CancellationToken ct = default);

    void SchedulePush(string localPath, Func<string, bool>? isDirtyOpenTab = null);

    Task<SyncAction> SyncFileNowAsync(string localPath, bool isOpenTabDirty = false, CancellationToken ct = default);

    Task PullChangesAsync(Func<string, bool>? isOpenTabDirty = null, CancellationToken ct = default);

    Task FlushQueueAsync(Func<string, bool>? isOpenTabDirty = null, CancellationToken ct = default);

    Task<DocumentRecord> OpenFromDriveAsync(
        string accountEmail,
        PickedDriveFile picked,
        string targetDirectory,
        CancellationToken ct = default);

    Task<string> AlsoMakeGoogleDocsCopyAsync(
        string localPath,
        string accountEmail,
        string? folderId = null,
        CancellationToken ct = default);

    Task ReplaceGoogleDocAsync(
        string localPath,
        string accountEmail,
        string driveFileId,
        CancellationToken ct = default);
}

public sealed class SyncEngine : ISyncEngine, IDisposable
{
    private static readonly TimeSpan DefaultDebounceDelay = TimeSpan.FromSeconds(5);

    private readonly IDocumentIndex _documentIndex;
    private readonly IVersionHistoryStore _versionHistory;
    private readonly IGoogleDriveClient _driveClient;
    private readonly IAccountTokenStore _accountStore;
    private readonly ISyncQueueStore _queueStore;
    private readonly INetworkStatusProvider _network;
    private readonly IOAuthConfigProvider? _oauthConfigProvider;
    private readonly TimeSpan _debounceDelay;

    private static readonly AsyncLocal<SyncEngine?> s_activeDebounceEngine = new();

    private readonly ConcurrentDictionary<string, SemaphoreSlim> _fileLocks = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, CancellationTokenSource> _pendingDebounces = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<Guid, Task> _inFlightDebounces = new();
    private readonly CancellationTokenSource _disposeCts = new();
    private readonly Lock _debounceLock = new();
    private volatile Func<string, bool>? _defaultDirtyCheck;
    private volatile bool _disposed;

    public SyncEngine(
        IDocumentIndex documentIndex,
        IVersionHistoryStore versionHistory,
        IGoogleDriveClient driveClient,
        IAccountTokenStore accountStore,
        ISyncQueueStore queueStore,
        INetworkStatusProvider network,
        IOAuthConfigProvider? oauthConfigProvider = null,
        TimeSpan? debounceDelay = null)
    {
        ArgumentNullException.ThrowIfNull(documentIndex);
        ArgumentNullException.ThrowIfNull(versionHistory);
        ArgumentNullException.ThrowIfNull(driveClient);
        ArgumentNullException.ThrowIfNull(accountStore);
        ArgumentNullException.ThrowIfNull(queueStore);
        ArgumentNullException.ThrowIfNull(network);

        _documentIndex = documentIndex;
        _versionHistory = versionHistory;
        _driveClient = driveClient;
        _accountStore = accountStore;
        _queueStore = queueStore;
        _network = network;
        _oauthConfigProvider = oauthConfigProvider;
        _debounceDelay = debounceDelay ?? DefaultDebounceDelay;

        _network.OnlineChanged += OnNetworkOnlineChanged;
    }

    public event EventHandler<SyncConflictEventArgs>? ConflictDetected;
    public event EventHandler<AccountReauthEventArgs>? AccountReauthRequired;
    public event EventHandler<AdminBlockedEventArgs>? AdminBlocked;
    public event EventHandler<DocumentSyncedEventArgs>? DocumentUpdatedFromRemote;
    public event EventHandler<string>? SyncStateChanged;

    public void SetOpenTabDirtyCheck(Func<string, bool>? isDirtyOpenTab)
    {
        _defaultDirtyCheck = isDirtyOpenTab;
    }

    public Task InitializeAsync(CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        _documentIndex.Initialize();
        _queueStore.Initialize();
        return Task.CompletedTask;
    }

    public async Task EnableSyncAsync(
        string localPath,
        string accountEmail,
        string? folderId = null,
        string? folderName = null,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(localPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(accountEmail);

        if (!File.Exists(localPath))
        {
            throw new FileNotFoundException($"Cannot enable sync because '{localPath}' does not exist.", localPath);
        }

        string key = NormalizePathKey(localPath);
        SemaphoreSlim gate = _fileLocks.GetOrAdd(key, static _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            DocumentRecord? existing = _documentIndex.GetByLocalPath(localPath);
            DocumentRecord record = (existing ?? new DocumentRecord { LocalPath = localPath }) with
            {
                AccountEmail = accountEmail.Trim(),
                SyncEnabled = true,
                DriveFolderId = folderId ?? existing?.DriveFolderId,
                DriveFolderName = folderName ?? existing?.DriveFolderName,
                LastError = null,
                UpdatedUtc = DateTimeOffset.UtcNow
            };

            if (!_network.IsOnline)
            {
                _documentIndex.Upsert(record with { SyncState = FileSyncState.Pending });
                _queueStore.Enqueue(localPath, record.AccountEmail!, "Upload");
                RaiseSyncStateChanged(localPath);
                return;
            }

            _documentIndex.Upsert(record);

            if (string.IsNullOrWhiteSpace(record.DriveFileId))
            {
                try
                {
                    string localSha = await ComputeFileSha256Async(localPath, ct).ConfigureAwait(false);
                    DriveFileMetadata uploaded = await _driveClient.UploadDocxForAccountAsync(
                        record.AccountEmail!,
                        localPath,
                        existingDriveFileId: null,
                        parentFolderId: record.DriveFolderId,
                        ct: ct).ConfigureAwait(false);

                    _documentIndex.Upsert(record with
                    {
                        DriveFileId = uploaded.FileId,
                        LastSyncedSha256 = localSha,
                        LastSyncedRevisionId = uploaded.HeadRevisionId,
                        SyncState = FileSyncState.Synced,
                        LastError = null,
                        UpdatedUtc = DateTimeOffset.UtcNow
                    });
                    _queueStore.RemoveByPath(localPath);
                    RaiseSyncStateChanged(localPath);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    await HandleSyncExceptionAsync(record, ex, enqueueOnOffline: true, ct).ConfigureAwait(false);
                }
            }
            else
            {
                bool isDirty = _defaultDirtyCheck?.Invoke(localPath) ?? false;
                await SyncLockedAsync(localPath, isOpenTabDirty: isDirty, enqueueOnOffline: true, ct).ConfigureAwait(false);
            }
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task DisableSyncAsync(string localPath, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(localPath);
        ct.ThrowIfCancellationRequested();

        CancelPendingDebounce(localPath);
        _queueStore.RemoveByPath(localPath);

        string key = NormalizePathKey(localPath);
        SemaphoreSlim gate = _fileLocks.GetOrAdd(key, static _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            DocumentRecord? existing = _documentIndex.GetByLocalPath(localPath);
            if (existing is null)
            {
                return;
            }

            _documentIndex.Upsert(existing with
            {
                SyncEnabled = false,
                SyncState = FileSyncState.LocalOnly,
                LastError = null,
                UpdatedUtc = DateTimeOffset.UtcNow
            });
            RaiseSyncStateChanged(localPath);
        }
        finally
        {
            gate.Release();
        }
    }

    public void SchedulePush(string localPath, Func<string, bool>? isDirtyOpenTab = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(localPath);
        if (_disposed)
        {
            return;
        }

        if (isDirtyOpenTab is not null)
        {
            _defaultDirtyCheck = isDirtyOpenTab;
        }

        DocumentRecord? record = _documentIndex.GetByLocalPath(localPath);
        if (record is null || !record.SyncEnabled || string.IsNullOrWhiteSpace(record.AccountEmail) || record.IsNativeGoogleDoc)
        {
            return;
        }

        if (!_network.IsOnline)
        {
            CancelPendingDebounce(localPath);
            if (_disposed)
            {
                return;
            }

            _documentIndex.Upsert(record with
            {
                SyncState = FileSyncState.Pending,
                LastError = null,
                UpdatedUtc = DateTimeOffset.UtcNow
            });
            _queueStore.Enqueue(localPath, record.AccountEmail, "Upload");
            RaiseSyncStateChanged(localPath);
            return;
        }

        string key = NormalizePathKey(localPath);
        Func<string, bool>? dirtyCheck = isDirtyOpenTab ?? _defaultDirtyCheck;
        lock (_debounceLock)
        {
            if (_disposed)
            {
                return;
            }

            if (_pendingDebounces.TryRemove(key, out CancellationTokenSource? oldCts))
            {
                oldCts.Cancel();
            }

            CancellationTokenSource cts = CancellationTokenSource.CreateLinkedTokenSource(_disposeCts.Token);
            CancellationToken token = cts.Token;
            _pendingDebounces[key] = cts;

            Guid taskId = Guid.NewGuid();
            Task debounceTask = Task.Run(async () =>
            {
                s_activeDebounceEngine.Value = this;
                try
                {
                    await Task.Delay(_debounceDelay, token).ConfigureAwait(false);
                    if (_disposed || token.IsCancellationRequested)
                    {
                        return;
                    }

                    bool dirty = dirtyCheck?.Invoke(localPath) ?? false;
                    if (_disposed || token.IsCancellationRequested)
                    {
                        return;
                    }

                    await SyncFileNowAsync(localPath, dirty, token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    // Replaced by newer schedule or cancelled.
                }
                catch
                {
                    // Exceptions inside SyncFileNowAsync are already recorded on DocumentRecord/queue.
                }
                finally
                {
                    s_activeDebounceEngine.Value = null;
                    lock (_debounceLock)
                    {
                        if (_pendingDebounces.TryGetValue(key, out CancellationTokenSource? current) && ReferenceEquals(current, cts))
                        {
                            _pendingDebounces.TryRemove(key, out _);
                        }

                        _inFlightDebounces.TryRemove(taskId, out _);
                    }

                    cts.Dispose();
                }
            });

            _inFlightDebounces[taskId] = debounceTask;
        }
    }

    public async Task<SyncAction> SyncFileNowAsync(
        string localPath,
        bool isOpenTabDirty = false,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(localPath);
        if (_disposed)
        {
            return SyncAction.None;
        }

        string key = NormalizePathKey(localPath);
        SemaphoreSlim gate = _fileLocks.GetOrAdd(key, static _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_disposed)
            {
                return SyncAction.None;
            }

            return await SyncLockedAsync(localPath, isOpenTabDirty, enqueueOnOffline: true, ct).ConfigureAwait(false);
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task PullChangesAsync(Func<string, bool>? isOpenTabDirty = null, CancellationToken ct = default)
    {
        if (!_network.IsOnline)
        {
            return;
        }

        if (isOpenTabDirty is not null)
        {
            _defaultDirtyCheck = isOpenTabDirty;
        }

        Func<string, bool>? dirtyCheck = isOpenTabDirty ?? _defaultDirtyCheck;
        IReadOnlyList<GoogleAccountRecord> accounts = _accountStore.GetAccounts();
        IReadOnlyList<DocumentRecord> syncEnabled = _documentIndex.GetSyncEnabled();

        foreach (GoogleAccountRecord account in accounts)
        {
            ct.ThrowIfCancellationRequested();
            if (account.NeedsReauth)
            {
                continue;
            }

            List<DocumentRecord> accountDocs = syncEnabled
                .Where(d => string.Equals(d.AccountEmail, account.Email, StringComparison.OrdinalIgnoreCase))
                .ToList();

            try
            {
                string? pageToken = _queueStore.GetChangePageToken(account.Email);
                if (string.IsNullOrWhiteSpace(pageToken))
                {
                    string startToken = await _driveClient.GetStartPageTokenAsync(account.Email, ct).ConfigureAwait(false);
                    _queueStore.SetChangePageToken(account.Email, startToken);

                    foreach (DocumentRecord doc in accountDocs)
                    {
                        bool dirty = dirtyCheck?.Invoke(doc.LocalPath) ?? false;
                        await SyncFileNowAsync(doc.LocalPath, dirty, ct).ConfigureAwait(false);
                    }

                    continue;
                }

                (IReadOnlyList<DriveChange> changes, string nextToken) = await _driveClient
                    .ListChangesAsync(account.Email, pageToken, ct)
                    .ConfigureAwait(false);

                Dictionary<string, DocumentRecord> byDriveId = accountDocs
                    .Where(d => !string.IsNullOrWhiteSpace(d.DriveFileId))
                    .GroupBy(d => d.DriveFileId!, StringComparer.Ordinal)
                    .ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);

                foreach (DriveChange change in changes)
                {
                    if (change.Removed || !byDriveId.TryGetValue(change.FileId, out DocumentRecord? doc))
                    {
                        continue;
                    }

                    bool dirty = dirtyCheck?.Invoke(doc.LocalPath) ?? false;
                    await SyncFileNowAsync(doc.LocalPath, dirty, ct).ConfigureAwait(false);
                }

                if (!string.IsNullOrWhiteSpace(nextToken))
                {
                    _queueStore.SetChangePageToken(account.Email, nextToken);
                }
            }
            catch (DriveTokenRevokedException ex)
            {
                await _accountStore.MarkNeedsReauthAsync(account.Email, true, ct).ConfigureAwait(false);
                AccountReauthRequired?.Invoke(this, new AccountReauthEventArgs(account.Email, ex.Message));
            }
            catch (DriveAdminBlockedException ex)
            {
                string clientId = ex.OAuthClientId ?? _oauthConfigProvider?.GetConfig()?.ClientId ?? string.Empty;
                AdminBlocked?.Invoke(this, new AdminBlockedEventArgs(account.Email, clientId, ex.Message));
            }
            catch (DriveOfflineException)
            {
                // Transient offline; try again on next poll.
            }
        }
    }

    public async Task FlushQueueAsync(Func<string, bool>? isOpenTabDirty = null, CancellationToken ct = default)
    {
        if (!_network.IsOnline)
        {
            return;
        }

        if (isOpenTabDirty is not null)
        {
            _defaultDirtyCheck = isOpenTabDirty;
        }

        Func<string, bool>? dirtyCheck = isOpenTabDirty ?? _defaultDirtyCheck;
        IReadOnlyList<SyncQueueItem> dueItems = _queueStore.GetDueItems(DateTimeOffset.UtcNow);

        foreach (SyncQueueItem item in dueItems)
        {
            ct.ThrowIfCancellationRequested();

            string key = NormalizePathKey(item.LocalPath);
            SemaphoreSlim gate = _fileLocks.GetOrAdd(key, static _ => new SemaphoreSlim(1, 1));
            await gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                bool dirty = dirtyCheck?.Invoke(item.LocalPath) ?? false;
                try
                {
                    await SyncLockedCoreAsync(item.LocalPath, dirty, enqueueOnOffline: false, throwOnSyncException: true, ct)
                        .ConfigureAwait(false);
                    _queueStore.MarkSucceeded(item.Id);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _queueStore.MarkRetryFailed(item.Id, ex.Message, DateTimeOffset.UtcNow);
                }
            }
            finally
            {
                gate.Release();
            }
        }
    }

    public async Task<DocumentRecord> OpenFromDriveAsync(
        string accountEmail,
        PickedDriveFile picked,
        string targetDirectory,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(accountEmail);
        ArgumentNullException.ThrowIfNull(picked);
        ArgumentException.ThrowIfNullOrWhiteSpace(targetDirectory);

        Directory.CreateDirectory(targetDirectory);
        string safeName = SanitizeFileName(picked.Name);
        if (!safeName.EndsWith(".docx", StringComparison.OrdinalIgnoreCase))
        {
            safeName += ".docx";
        }

        string localPath = ResolveTargetPath(targetDirectory, safeName, picked.FileId);
        string key = NormalizePathKey(localPath);
        SemaphoreSlim gate = _fileLocks.GetOrAdd(key, static _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (File.Exists(localPath))
            {
                byte[] existingBytes = await File.ReadAllBytesAsync(localPath, ct).ConfigureAwait(false);
                await _versionHistory.SaveVersionAsync(localPath, existingBytes, "PreSyncPull", ct).ConfigureAwait(false);
            }

            DriveFileMetadata meta;
            if (picked.IsNativeGoogleDoc)
            {
                meta = await _driveClient.ExportGoogleDocAsDocxAsync(accountEmail, picked.FileId, localPath, ct)
                    .ConfigureAwait(false);
            }
            else
            {
                await _driveClient.DownloadFileAsync(accountEmail, picked.FileId, localPath, ct).ConfigureAwait(false);
                meta = await _driveClient.GetFileMetadataAsync(accountEmail, picked.FileId, ct).ConfigureAwait(false);
            }

            string sha = await ComputeFileSha256Async(localPath, ct).ConfigureAwait(false);
            DateTimeOffset now = DateTimeOffset.UtcNow;

            var record = new DocumentRecord
            {
                LocalPath = localPath,
                DriveFileId = picked.FileId,
                AccountEmail = accountEmail.Trim(),
                SyncEnabled = true,
                LastSyncedSha256 = sha,
                LastSyncedRevisionId = meta.HeadRevisionId,
                SyncState = FileSyncState.Synced,
                DriveFolderId = meta.ParentFolderId,
                IsNativeGoogleDoc = picked.IsNativeGoogleDoc,
                LastError = null,
                LastOpenedUtc = now,
                UpdatedUtc = now
            };

            _documentIndex.Upsert(record);
            RaiseSyncStateChanged(localPath);
            return record;
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task<string> AlsoMakeGoogleDocsCopyAsync(
        string localPath,
        string accountEmail,
        string? folderId = null,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(localPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(accountEmail);

        if (!File.Exists(localPath))
        {
            throw new FileNotFoundException($"Source file '{localPath}' was not found.", localPath);
        }

        string title = Path.GetFileNameWithoutExtension(localPath);
        DriveFileMetadata created = await _driveClient.CreateGoogleDocsCopyAsync(
            accountEmail,
            localPath,
            title,
            folderId,
            ct).ConfigureAwait(false);
        return created.FileId;
    }

    public async Task ReplaceGoogleDocAsync(
        string localPath,
        string accountEmail,
        string driveFileId,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(localPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(accountEmail);
        ArgumentException.ThrowIfNullOrWhiteSpace(driveFileId);

        if (!File.Exists(localPath))
        {
            throw new FileNotFoundException($"Source file '{localPath}' was not found.", localPath);
        }

        string key = NormalizePathKey(localPath);
        SemaphoreSlim gate = _fileLocks.GetOrAdd(key, static _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            DriveFileMetadata updated = await _driveClient.ReplaceGoogleDocWithDocxAsync(
                accountEmail,
                driveFileId,
                localPath,
                ct).ConfigureAwait(false);

            string sha = await ComputeFileSha256Async(localPath, ct).ConfigureAwait(false);
            DocumentRecord? existing = _documentIndex.GetByLocalPath(localPath);
            DocumentRecord record = (existing ?? new DocumentRecord { LocalPath = localPath }) with
            {
                DriveFileId = driveFileId,
                AccountEmail = accountEmail.Trim(),
                SyncEnabled = existing?.SyncEnabled ?? true,
                LastSyncedSha256 = sha,
                LastSyncedRevisionId = updated.HeadRevisionId,
                SyncState = FileSyncState.Synced,
                IsNativeGoogleDoc = true,
                LastError = null,
                UpdatedUtc = DateTimeOffset.UtcNow
            };
            _documentIndex.Upsert(record);
            RaiseSyncStateChanged(localPath);
        }
        finally
        {
            gate.Release();
        }
    }

    public void Dispose()
    {
        Task[] tasksToWait;
        lock (_debounceLock)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _network.OnlineChanged -= OnNetworkOnlineChanged;
            _disposeCts.Cancel();

            foreach (CancellationTokenSource cts in _pendingDebounces.Values)
            {
                cts.Cancel();
            }

            _pendingDebounces.Clear();
            tasksToWait = [.. _inFlightDebounces.Values];
        }

        if (!ReferenceEquals(s_activeDebounceEngine.Value, this))
        {
            if (tasksToWait.Length > 0)
            {
                try
                {
                    Task.WhenAll(tasksToWait).GetAwaiter().GetResult();
                }
                catch
                {
                    // Individual tasks already handle/record their own errors.
                }
            }

            _disposeCts.Dispose();
        }
    }

    private Task<SyncAction> SyncLockedAsync(
        string localPath,
        bool isOpenTabDirty,
        bool enqueueOnOffline,
        CancellationToken ct) =>
        SyncLockedCoreAsync(localPath, isOpenTabDirty, enqueueOnOffline, throwOnSyncException: false, ct);

    private async Task<SyncAction> SyncLockedCoreAsync(
        string localPath,
        bool isOpenTabDirty,
        bool enqueueOnOffline,
        bool throwOnSyncException,
        CancellationToken ct)
    {
        if (_disposed)
        {
            return SyncAction.None;
        }

        DocumentRecord? record = _documentIndex.GetByLocalPath(localPath);
        if (record is null || !record.SyncEnabled || string.IsNullOrWhiteSpace(record.AccountEmail))
        {
            return SyncAction.None;
        }

        if (record.IsNativeGoogleDoc)
        {
            return SyncAction.None;
        }

        if (!File.Exists(localPath))
        {
            return SyncAction.None;
        }

        if (!_network.IsOnline)
        {
            var offlineEx = new DriveOfflineException("Device is offline.");
            await HandleSyncExceptionAsync(record, offlineEx, enqueueOnOffline, ct).ConfigureAwait(false);
            if (throwOnSyncException)
            {
                throw offlineEx;
            }

            return SyncAction.None;
        }

        try
        {
            string localSha = await ComputeFileSha256Async(localPath, ct).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(record.DriveFileId))
            {
                ct.ThrowIfCancellationRequested();
                if (_disposed)
                {
                    return SyncAction.None;
                }

                DriveFileMetadata uploaded = await _driveClient.UploadDocxForAccountAsync(
                    record.AccountEmail,
                    localPath,
                    existingDriveFileId: null,
                    parentFolderId: record.DriveFolderId,
                    ct: ct).ConfigureAwait(false);

                _documentIndex.Upsert(record with
                {
                    DriveFileId = uploaded.FileId,
                    LastSyncedSha256 = localSha,
                    LastSyncedRevisionId = uploaded.HeadRevisionId,
                    SyncState = FileSyncState.Synced,
                    LastError = null,
                    UpdatedUtc = DateTimeOffset.UtcNow
                });
                _queueStore.RemoveByPath(localPath);
                RaiseSyncStateChanged(localPath);
                return SyncAction.Upload;
            }

            DriveFileMetadata remoteMeta = await _driveClient.GetFileMetadataAsync(
                record.AccountEmail,
                record.DriveFileId,
                ct).ConfigureAwait(false);

            bool localChanged = !string.Equals(localSha, record.LastSyncedSha256, StringComparison.OrdinalIgnoreCase);
            bool remoteChanged = !string.Equals(remoteMeta.HeadRevisionId, record.LastSyncedRevisionId, StringComparison.Ordinal);

            SyncAction decision = SyncRules.Decide(localChanged, remoteChanged);
            switch (decision)
            {
                case SyncAction.None:
                    if (record.SyncState != FileSyncState.Synced || record.LastError is not null)
                    {
                        _documentIndex.Upsert(record with
                        {
                            SyncState = FileSyncState.Synced,
                            LastError = null,
                            UpdatedUtc = DateTimeOffset.UtcNow
                        });
                        RaiseSyncStateChanged(localPath);
                    }

                    _queueStore.RemoveByPath(localPath);
                    return SyncAction.None;

                case SyncAction.Upload:
                    {
                        // Pre-upload revision check to prevent overwriting concurrent Drive edits.
                        DriveFileMetadata preUploadMeta = await _driveClient.GetFileMetadataAsync(
                            record.AccountEmail,
                            record.DriveFileId,
                            ct).ConfigureAwait(false);

                        if (!string.IsNullOrWhiteSpace(record.LastSyncedRevisionId) &&
                            !string.Equals(preUploadMeta.HeadRevisionId, record.LastSyncedRevisionId, StringComparison.Ordinal))
                        {
                            return await HandleConflictAsync(record, localPath, ct).ConfigureAwait(false);
                        }

                        ct.ThrowIfCancellationRequested();
                        if (_disposed)
                        {
                            return SyncAction.None;
                        }

                        DriveFileMetadata uploaded = await _driveClient.UploadDocxForAccountAsync(
                            record.AccountEmail,
                            localPath,
                            existingDriveFileId: record.DriveFileId,
                            parentFolderId: record.DriveFolderId,
                            ct: ct).ConfigureAwait(false);

                        _documentIndex.Upsert(record with
                        {
                            LastSyncedSha256 = localSha,
                            LastSyncedRevisionId = uploaded.HeadRevisionId,
                            SyncState = FileSyncState.Synced,
                            LastError = null,
                            UpdatedUtc = DateTimeOffset.UtcNow
                        });
                        _queueStore.RemoveByPath(localPath);
                        RaiseSyncStateChanged(localPath);
                        return SyncAction.Upload;
                    }

                case SyncAction.Download:
                    {
                        if (isOpenTabDirty || (_defaultDirtyCheck?.Invoke(localPath) ?? false))
                        {
                            return await HandleConflictAsync(record, localPath, ct).ConfigureAwait(false);
                        }

                        byte[] currentBytes = await File.ReadAllBytesAsync(localPath, ct).ConfigureAwait(false);
                        await _versionHistory.SaveVersionAsync(localPath, currentBytes, "PreSyncPull", ct).ConfigureAwait(false);

                        if (isOpenTabDirty || (_defaultDirtyCheck?.Invoke(localPath) ?? false))
                        {
                            return await HandleConflictAsync(record, localPath, ct).ConfigureAwait(false);
                        }

                        ct.ThrowIfCancellationRequested();
                        if (_disposed)
                        {
                            return SyncAction.None;
                        }

                        await _driveClient.DownloadFileAsync(record.AccountEmail, record.DriveFileId, localPath, ct)
                            .ConfigureAwait(false);

                        string downloadedSha = await ComputeFileSha256Async(localPath, ct).ConfigureAwait(false);
                        _documentIndex.Upsert(record with
                        {
                            LastSyncedSha256 = downloadedSha,
                            LastSyncedRevisionId = remoteMeta.HeadRevisionId,
                            SyncState = FileSyncState.Synced,
                            LastError = null,
                            UpdatedUtc = DateTimeOffset.UtcNow
                        });
                        _queueStore.RemoveByPath(localPath);
                        RaiseSyncStateChanged(localPath);
                        DocumentUpdatedFromRemote?.Invoke(
                            this,
                            new DocumentSyncedEventArgs(localPath, record.DriveFileId, SyncAction.Download));
                        return SyncAction.Download;
                    }

                case SyncAction.ConflictKeepBoth:
                    return await HandleConflictAsync(record, localPath, ct).ConfigureAwait(false);

                default:
                    return SyncAction.None;
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            await HandleSyncExceptionAsync(record, ex, enqueueOnOffline, ct).ConfigureAwait(false);
            if (throwOnSyncException)
            {
                throw;
            }

            return SyncAction.None;
        }
    }

    private async Task<SyncAction> HandleConflictAsync(DocumentRecord record, string localPath, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (_disposed)
        {
            return SyncAction.None;
        }

        string conflictPath = BuildUniqueConflictPath(localPath);
        await _driveClient.DownloadFileAsync(record.AccountEmail!, record.DriveFileId!, conflictPath, ct)
            .ConfigureAwait(false);

        _documentIndex.Upsert(record with
        {
            SyncState = FileSyncState.Conflict,
            LastError = null,
            UpdatedUtc = DateTimeOffset.UtcNow
        });
        _queueStore.RemoveByPath(localPath);
        RaiseSyncStateChanged(localPath);
        ConflictDetected?.Invoke(this, new SyncConflictEventArgs(localPath, conflictPath, record.DriveFileId!));
        return SyncAction.ConflictKeepBoth;
    }

    private async Task HandleSyncExceptionAsync(
        DocumentRecord record,
        Exception ex,
        bool enqueueOnOffline,
        CancellationToken ct)
    {
        string accountEmail = record.AccountEmail ?? string.Empty;

        switch (ex)
        {
            case DriveOfflineException:
                _documentIndex.Upsert(record with
                {
                    SyncState = FileSyncState.Pending,
                    LastError = ex.Message,
                    UpdatedUtc = DateTimeOffset.UtcNow
                });
                if (enqueueOnOffline && !string.IsNullOrWhiteSpace(accountEmail))
                {
                    _queueStore.Enqueue(record.LocalPath, accountEmail, "Upload", ex.Message);
                }

                RaiseSyncStateChanged(record.LocalPath);
                break;

            case DriveTokenRevokedException:
                if (!string.IsNullOrWhiteSpace(accountEmail))
                {
                    await _accountStore.MarkNeedsReauthAsync(accountEmail, true, ct).ConfigureAwait(false);
                }

                _documentIndex.Upsert(record with
                {
                    SyncState = FileSyncState.Error,
                    LastError = ex.Message,
                    UpdatedUtc = DateTimeOffset.UtcNow
                });
                RaiseSyncStateChanged(record.LocalPath);
                AccountReauthRequired?.Invoke(this, new AccountReauthEventArgs(accountEmail, ex.Message));
                break;

            case DriveAdminBlockedException adminEx:
                string clientId = adminEx.OAuthClientId ?? _oauthConfigProvider?.GetConfig()?.ClientId ?? string.Empty;
                _documentIndex.Upsert(record with
                {
                    SyncState = FileSyncState.Error,
                    LastError = adminEx.Message,
                    UpdatedUtc = DateTimeOffset.UtcNow
                });
                RaiseSyncStateChanged(record.LocalPath);
                AdminBlocked?.Invoke(this, new AdminBlockedEventArgs(accountEmail, clientId, adminEx.Message));
                break;

            default:
                _documentIndex.Upsert(record with
                {
                    SyncState = FileSyncState.Error,
                    LastError = ex.Message,
                    UpdatedUtc = DateTimeOffset.UtcNow
                });
                RaiseSyncStateChanged(record.LocalPath);
                break;
        }
    }

    private void OnNetworkOnlineChanged(object? sender, bool isOnline)
    {
        if (!isOnline)
        {
            return;
        }

        lock (_debounceLock)
        {
            if (_disposed)
            {
                return;
            }

            CancellationToken token = _disposeCts.Token;
            Guid taskId = Guid.NewGuid();
            Task task = Task.Run(async () =>
            {
                s_activeDebounceEngine.Value = this;
                try
                {
                    await FlushQueueAsync(_defaultDirtyCheck, token).ConfigureAwait(false);
                }
                catch
                {
                    // Background reconnect flush should never crash the process.
                }
                finally
                {
                    s_activeDebounceEngine.Value = null;
                    lock (_debounceLock)
                    {
                        _inFlightDebounces.TryRemove(taskId, out _);
                    }
                }
            });

            _inFlightDebounces[taskId] = task;
        }
    }

    private void CancelPendingDebounce(string localPath)
    {
        string key = NormalizePathKey(localPath);
        lock (_debounceLock)
        {
            if (_pendingDebounces.TryRemove(key, out CancellationTokenSource? cts))
            {
                cts.Cancel();
            }
        }
    }

    private void RaiseSyncStateChanged(string localPath) =>
        SyncStateChanged?.Invoke(this, localPath);

    private string ResolveTargetPath(string targetDirectory, string fileName, string driveFileId)
    {
        string candidate = Path.Combine(targetDirectory, fileName);
        if (!File.Exists(candidate))
        {
            return candidate;
        }

        DocumentRecord? existing = _documentIndex.GetByLocalPath(candidate);
        if (existing is not null && string.Equals(existing.DriveFileId, driveFileId, StringComparison.Ordinal))
        {
            return candidate;
        }

        string stem = Path.GetFileNameWithoutExtension(fileName);
        string ext = Path.GetExtension(fileName);
        int counter = 2;
        while (true)
        {
            string numbered = Path.Combine(targetDirectory, $"{stem} ({counter}){ext}");
            if (!File.Exists(numbered))
            {
                return numbered;
            }

            DocumentRecord? numberedRecord = _documentIndex.GetByLocalPath(numbered);
            if (numberedRecord is not null && string.Equals(numberedRecord.DriveFileId, driveFileId, StringComparison.Ordinal))
            {
                return numbered;
            }

            counter++;
        }
    }

    private static string BuildUniqueConflictPath(string localPath)
    {
        string dir = Path.GetDirectoryName(localPath) ?? string.Empty;
        string fileName = Path.GetFileName(localPath);
        string conflictName = SyncRules.BuildConflictFileName(fileName, DateOnly.FromDateTime(DateTime.UtcNow));
        string candidate = Path.Combine(dir, conflictName);
        if (!File.Exists(candidate))
        {
            return candidate;
        }

        string stem = Path.GetFileNameWithoutExtension(conflictName);
        string ext = Path.GetExtension(conflictName);
        int counter = 2;
        while (true)
        {
            string numbered = Path.Combine(dir, $"{stem} ({counter}){ext}");
            if (!File.Exists(numbered))
            {
                return numbered;
            }

            counter++;
        }
    }

    private static string SanitizeFileName(string name)
    {
        char[] invalid = Path.GetInvalidFileNameChars();
        var chars = name.Trim().Select(c => invalid.Contains(c) ? '_' : c).ToArray();
        string cleaned = new(chars);
        return string.IsNullOrWhiteSpace(cleaned) ? "Document.docx" : cleaned;
    }

    private static string NormalizePathKey(string localPath) =>
        Path.GetFullPath(localPath).ToLowerInvariant();

    private static async Task<string> ComputeFileSha256Async(string localPath, CancellationToken ct)
    {
        await using FileStream stream = File.OpenRead(localPath);
        byte[] hash = await SHA256.HashDataAsync(stream, ct).ConfigureAwait(false);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }
}
