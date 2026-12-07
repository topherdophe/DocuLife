using System.Globalization;
using DocuLife.Sync.Drive;

namespace DocuLife.Sync.Tests;

public sealed class FakeDriveClient : IGoogleDriveClient
{
    public const string DocxMimeType = "application/vnd.openxmlformats-officedocument.wordprocessingml.document";
    public const string GoogleDocMimeType = "application/vnd.google-apps.document";

    private sealed class StoredFile
    {
        public required string FileId { get; init; }
        public required string AccountEmail { get; init; }
        public required string Name { get; set; }
        public required string MimeType { get; set; }
        public required int RevisionNumber { get; set; }
        public required DateTimeOffset ModifiedUtc { get; set; }
        public string? ParentFolderId { get; set; }
        public required bool IsNativeGoogleDoc { get; set; }
        public required byte[] Content { get; set; }
        public bool Removed { get; set; }

        public string HeadRevisionId => $"rev-{RevisionNumber}";

        public DriveFileMetadata ToMetadata() => new(
            FileId,
            Name,
            MimeType,
            HeadRevisionId,
            ModifiedUtc,
            ParentFolderId,
            IsNativeGoogleDoc);
    }

    private sealed record ChangeLogEntry(long Token, DriveChange Change);

    private readonly Lock _gate = new();
    private readonly Dictionary<string, StoredFile> _files = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<DriveFolder>> _foldersByAccount = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, List<ChangeLogEntry>> _changesByAccount = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, int> _metadataCallsByFile = new(StringComparer.Ordinal);
    private readonly HashSet<string> _revokedAccounts = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> _adminBlockedAccounts = new(StringComparer.OrdinalIgnoreCase);

    private long _nextFileSeq;
    private long _changeSeq;

    public bool SimulateOffline { get; set; }
    public bool SimulateTokenRevoked { get; set; }
    public string? SimulateAdminBlockedClientId { get; set; }
    public string DefaultAccountEmail { get; set; } = "default@example.com";

    /// <summary>
    /// Invoked immediately before processing an upload (<c>(accountEmail, existingDriveFileId)</c>).
    /// </summary>
    public Action<string, string?>? BeforeUploadHook { get; set; }

    /// <summary>
    /// Invoked during <see cref="GetFileMetadataAsync"/> with <c>(driveFileId, oneBasedCallCount)</c>.
    /// </summary>
    public Action<string, int>? OnGetMetadataHook { get; set; }

    public void SetAccountTokenRevoked(string accountEmail, bool revoked)
    {
        lock (_gate)
        {
            if (revoked)
            {
                _revokedAccounts.Add(accountEmail);
            }
            else
            {
                _revokedAccounts.Remove(accountEmail);
            }
        }
    }

    public void SetAccountAdminBlocked(string accountEmail, string? clientId)
    {
        lock (_gate)
        {
            if (string.IsNullOrWhiteSpace(clientId))
            {
                _adminBlockedAccounts.Remove(accountEmail);
            }
            else
            {
                _adminBlockedAccounts[accountEmail] = clientId;
            }
        }
    }

    public void SimulateAdminBlocked(string clientId) => SimulateAdminBlockedClientId = clientId;

    public DriveFileMetadata SeedFile(
        string accountEmail,
        string fileId,
        string name,
        byte[] content,
        bool isNativeGoogleDoc = false,
        string? parentFolderId = null,
        int revisionNumber = 1)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(accountEmail);
        ArgumentException.ThrowIfNullOrWhiteSpace(fileId);
        ArgumentException.ThrowIfNullOrWhiteSpace(name);

        lock (_gate)
        {
            var entry = new StoredFile
            {
                FileId = fileId,
                AccountEmail = accountEmail.Trim(),
                Name = name,
                MimeType = isNativeGoogleDoc ? GoogleDocMimeType : DocxMimeType,
                RevisionNumber = revisionNumber,
                ModifiedUtc = DateTimeOffset.UtcNow,
                ParentFolderId = parentFolderId,
                IsNativeGoogleDoc = isNativeGoogleDoc,
                Content = content.ToArray()
            };
            _files[fileId] = entry;
            RecordChangeLocked(entry.AccountEmail, new DriveChange(fileId, Removed: false, entry.ToMetadata()));
            return entry.ToMetadata();
        }
    }

    public DriveFileMetadata SimulateRemoteEdit(string accountEmail, string fileId, byte[] newContent)
    {
        lock (_gate)
        {
            if (!_files.TryGetValue(fileId, out StoredFile? entry) ||
                !string.Equals(entry.AccountEmail, accountEmail.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                throw new FileNotFoundException($"Drive file '{fileId}' not found for '{accountEmail}'.");
            }

            entry.Content = newContent.ToArray();
            entry.RevisionNumber++;
            entry.ModifiedUtc = DateTimeOffset.UtcNow;
            DriveFileMetadata meta = entry.ToMetadata();
            RecordChangeLocked(entry.AccountEmail, new DriveChange(fileId, Removed: false, meta));
            return meta;
        }
    }

    public void SeedFolder(string accountEmail, string folderId, string name)
    {
        lock (_gate)
        {
            if (!_foldersByAccount.TryGetValue(accountEmail.Trim(), out List<DriveFolder>? folders))
            {
                folders = [];
                _foldersByAccount[accountEmail.Trim()] = folders;
            }

            folders.Add(new DriveFolder(folderId, name));
        }
    }

    public byte[] GetStoredBytes(string fileId)
    {
        lock (_gate)
        {
            if (!_files.TryGetValue(fileId, out StoredFile? entry))
            {
                throw new FileNotFoundException($"Drive file '{fileId}' not found.");
            }

            return entry.Content.ToArray();
        }
    }

    public DriveFileMetadata? TryGetMetadata(string fileId)
    {
        lock (_gate)
        {
            return _files.TryGetValue(fileId, out StoredFile? entry) ? entry.ToMetadata() : null;
        }
    }

    public IReadOnlyList<DriveFileMetadata> ListAccountFiles(string accountEmail)
    {
        lock (_gate)
        {
            return _files.Values
                .Where(f => !f.Removed && string.Equals(f.AccountEmail, accountEmail.Trim(), StringComparison.OrdinalIgnoreCase))
                .Select(f => f.ToMetadata())
                .ToList();
        }
    }

    public async Task<(string FileId, string RevisionId)> UploadDocxAsync(
        string localPath,
        string? existingDriveFileId,
        CancellationToken ct = default)
    {
        DriveFileMetadata uploaded = await UploadDocxForAccountAsync(
            DefaultAccountEmail,
            localPath,
            existingDriveFileId,
            parentFolderId: null,
            ct).ConfigureAwait(false);
        return (uploaded.FileId, uploaded.HeadRevisionId);
    }

    public async Task<string> GetHeadRevisionIdAsync(string driveFileId, CancellationToken ct = default)
    {
        DriveFileMetadata meta = await GetFileMetadataAsync(DefaultAccountEmail, driveFileId, ct).ConfigureAwait(false);
        return meta.HeadRevisionId;
    }

    public Task DownloadDocxAsync(string driveFileId, string destinationPath, CancellationToken ct = default) =>
        DownloadFileAsync(DefaultAccountEmail, driveFileId, destinationPath, ct);

    public async Task<DriveFileMetadata> UploadDocxForAccountAsync(
        string accountEmail,
        string localPath,
        string? existingDriveFileId = null,
        string? parentFolderId = null,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        ThrowIfFaultInjected(accountEmail);

        BeforeUploadHook?.Invoke(accountEmail, existingDriveFileId);
        byte[] bytes = await File.ReadAllBytesAsync(localPath, ct).ConfigureAwait(false);

        lock (_gate)
        {
            ThrowIfFaultInjected(accountEmail);
            StoredFile entry;
            if (string.IsNullOrWhiteSpace(existingDriveFileId))
            {
                long seq = Interlocked.Increment(ref _nextFileSeq);
                string newId = $"fake-file-{seq}";
                entry = new StoredFile
                {
                    FileId = newId,
                    AccountEmail = accountEmail.Trim(),
                    Name = Path.GetFileName(localPath),
                    MimeType = DocxMimeType,
                    RevisionNumber = 1,
                    ModifiedUtc = DateTimeOffset.UtcNow,
                    ParentFolderId = parentFolderId,
                    IsNativeGoogleDoc = false,
                    Content = bytes
                };
                _files[newId] = entry;
            }
            else
            {
                if (!_files.TryGetValue(existingDriveFileId, out entry!))
                {
                    throw new FileNotFoundException($"Drive file '{existingDriveFileId}' not found.");
                }

                entry.Name = Path.GetFileName(localPath);
                entry.Content = bytes;
                entry.RevisionNumber++;
                entry.ModifiedUtc = DateTimeOffset.UtcNow;
                if (!string.IsNullOrWhiteSpace(parentFolderId))
                {
                    entry.ParentFolderId = parentFolderId;
                }
            }

            DriveFileMetadata meta = entry.ToMetadata();
            RecordChangeLocked(entry.AccountEmail, new DriveChange(entry.FileId, Removed: false, meta));
            return meta;
        }
    }

    public Task<DriveFileMetadata> GetFileMetadataAsync(
        string accountEmail,
        string driveFileId,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        ThrowIfFaultInjected(accountEmail);

        int callCount;
        lock (_gate)
        {
            _metadataCallsByFile.TryGetValue(driveFileId, out int previous);
            callCount = previous + 1;
            _metadataCallsByFile[driveFileId] = callCount;
        }

        OnGetMetadataHook?.Invoke(driveFileId, callCount);

        lock (_gate)
        {
            ThrowIfFaultInjected(accountEmail);
            if (!_files.TryGetValue(driveFileId, out StoredFile? entry) || entry.Removed)
            {
                throw new FileNotFoundException($"Drive file '{driveFileId}' not found.");
            }

            return Task.FromResult(entry.ToMetadata());
        }
    }

    public async Task DownloadFileAsync(
        string accountEmail,
        string driveFileId,
        string destinationPath,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        byte[] content;

        lock (_gate)
        {
            ThrowIfFaultInjected(accountEmail);
            if (!_files.TryGetValue(driveFileId, out StoredFile? entry) || entry.Removed)
            {
                throw new FileNotFoundException($"Drive file '{driveFileId}' not found.");
            }

            content = entry.Content.ToArray();
        }

        await WriteAtomicAsync(destinationPath, content, ct).ConfigureAwait(false);
    }

    public async Task<DriveFileMetadata> ExportGoogleDocAsDocxAsync(
        string accountEmail,
        string googleDocFileId,
        string destinationPath,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        DriveFileMetadata meta;
        byte[] content;

        lock (_gate)
        {
            ThrowIfFaultInjected(accountEmail);
            if (!_files.TryGetValue(googleDocFileId, out StoredFile? entry) || entry.Removed)
            {
                throw new FileNotFoundException($"Google Doc '{googleDocFileId}' not found.");
            }

            content = entry.Content.ToArray();
            meta = entry.ToMetadata();
        }

        await WriteAtomicAsync(destinationPath, content, ct).ConfigureAwait(false);
        return meta;
    }

    public async Task<DriveFileMetadata> ReplaceGoogleDocWithDocxAsync(
        string accountEmail,
        string googleDocFileId,
        string localDocxPath,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        ThrowIfFaultInjected(accountEmail);
        byte[] bytes = await File.ReadAllBytesAsync(localDocxPath, ct).ConfigureAwait(false);

        lock (_gate)
        {
            ThrowIfFaultInjected(accountEmail);
            if (!_files.TryGetValue(googleDocFileId, out StoredFile? entry) || entry.Removed)
            {
                throw new FileNotFoundException($"Google Doc '{googleDocFileId}' not found.");
            }

            entry.Content = bytes;
            entry.RevisionNumber++;
            entry.ModifiedUtc = DateTimeOffset.UtcNow;
            entry.IsNativeGoogleDoc = true;
            entry.MimeType = GoogleDocMimeType;

            DriveFileMetadata meta = entry.ToMetadata();
            RecordChangeLocked(entry.AccountEmail, new DriveChange(entry.FileId, Removed: false, meta));
            return meta;
        }
    }

    public async Task<DriveFileMetadata> CreateGoogleDocsCopyAsync(
        string accountEmail,
        string localDocxPath,
        string? title = null,
        string? parentFolderId = null,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        ThrowIfFaultInjected(accountEmail);
        byte[] bytes = await File.ReadAllBytesAsync(localDocxPath, ct).ConfigureAwait(false);

        lock (_gate)
        {
            ThrowIfFaultInjected(accountEmail);
            long seq = Interlocked.Increment(ref _nextFileSeq);
            string newId = $"fake-gdoc-{seq}";
            var entry = new StoredFile
            {
                FileId = newId,
                AccountEmail = accountEmail.Trim(),
                Name = string.IsNullOrWhiteSpace(title) ? Path.GetFileNameWithoutExtension(localDocxPath) : title,
                MimeType = GoogleDocMimeType,
                RevisionNumber = 1,
                ModifiedUtc = DateTimeOffset.UtcNow,
                ParentFolderId = parentFolderId,
                IsNativeGoogleDoc = true,
                Content = bytes
            };
            _files[newId] = entry;

            DriveFileMetadata meta = entry.ToMetadata();
            RecordChangeLocked(entry.AccountEmail, new DriveChange(entry.FileId, Removed: false, meta));
            return meta;
        }
    }

    public Task<IReadOnlyList<DriveFolder>> ListFoldersAsync(string accountEmail, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        lock (_gate)
        {
            ThrowIfFaultInjected(accountEmail);
            if (_foldersByAccount.TryGetValue(accountEmail.Trim(), out List<DriveFolder>? folders))
            {
                return Task.FromResult<IReadOnlyList<DriveFolder>>(folders.ToList());
            }

            return Task.FromResult<IReadOnlyList<DriveFolder>>(Array.Empty<DriveFolder>());
        }
    }

    public Task<string> GetStartPageTokenAsync(string accountEmail, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        lock (_gate)
        {
            ThrowIfFaultInjected(accountEmail);
            long current = Interlocked.Read(ref _changeSeq);
            return Task.FromResult(current.ToString(CultureInfo.InvariantCulture));
        }
    }

    public Task<(IReadOnlyList<DriveChange> Changes, string NextPageToken)> ListChangesAsync(
        string accountEmail,
        string pageToken,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        lock (_gate)
        {
            ThrowIfFaultInjected(accountEmail);
            long sinceToken = long.TryParse(pageToken, NumberStyles.Integer, CultureInfo.InvariantCulture, out long parsed)
                ? parsed
                : 0;

            List<DriveChange> matching = [];
            if (_changesByAccount.TryGetValue(accountEmail.Trim(), out List<ChangeLogEntry>? log))
            {
                matching = log
                    .Where(c => c.Token > sinceToken)
                    .Select(c => c.Change)
                    .ToList();
            }

            long latest = Interlocked.Read(ref _changeSeq);
            return Task.FromResult<(IReadOnlyList<DriveChange>, string)>(
                (matching, latest.ToString(CultureInfo.InvariantCulture)));
        }
    }

    private void RecordChangeLocked(string accountEmail, DriveChange change)
    {
        long token = Interlocked.Increment(ref _changeSeq);
        if (!_changesByAccount.TryGetValue(accountEmail, out List<ChangeLogEntry>? log))
        {
            log = [];
            _changesByAccount[accountEmail] = log;
        }

        log.Add(new ChangeLogEntry(token, change));
    }

    private void ThrowIfFaultInjected(string accountEmail)
    {
        if (SimulateOffline)
        {
            throw new DriveOfflineException("Simulated offline network condition.");
        }

        if (SimulateTokenRevoked || _revokedAccounts.Contains(accountEmail.Trim()))
        {
            throw new DriveTokenRevokedException(accountEmail, $"Token revoked for {accountEmail}.");
        }

        if (_adminBlockedAccounts.TryGetValue(accountEmail.Trim(), out string? accountClientId))
        {
            throw new DriveAdminBlockedException(
                accountClientId,
                SyncRules.FormatAdminBlockedMessage(accountClientId));
        }

        if (!string.IsNullOrWhiteSpace(SimulateAdminBlockedClientId))
        {
            throw new DriveAdminBlockedException(
                SimulateAdminBlockedClientId,
                SyncRules.FormatAdminBlockedMessage(SimulateAdminBlockedClientId));
        }
    }

    private static async Task WriteAtomicAsync(string destinationPath, byte[] bytes, CancellationToken ct)
    {
        string? dir = Path.GetDirectoryName(destinationPath);
        if (!string.IsNullOrWhiteSpace(dir))
        {
            Directory.CreateDirectory(dir);
        }

        string tmpPath = $"{destinationPath}.{Guid.NewGuid():N}.tmp";
        await File.WriteAllBytesAsync(tmpPath, bytes, ct).ConfigureAwait(false);
        File.Move(tmpPath, destinationPath, overwrite: true);
    }
}
