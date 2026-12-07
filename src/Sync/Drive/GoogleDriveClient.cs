using System.Net;
using System.Net.Sockets;
using DocuLife.Sync.Auth;
using Google;
using Google.Apis.Auth.OAuth2;
using Google.Apis.Auth.OAuth2.Responses;
using Google.Apis.Download;
using Google.Apis.Drive.v3;
using Google.Apis.Services;
using Google.Apis.Upload;

namespace DocuLife.Sync.Drive;

public sealed class GoogleDriveClient : IGoogleDriveClient
{
    public const string DocxMimeType = "application/vnd.openxmlformats-officedocument.wordprocessingml.document";
    public const string GoogleDocMimeType = "application/vnd.google-apps.document";
    public const string GoogleFolderMimeType = "application/vnd.google-apps.folder";

    private const string FileFields = "id, name, mimeType, headRevisionId, modifiedTimeDateTimeOffset, parents";

    private readonly IGoogleAuthService _authService;
    private readonly IAccountTokenStore _accountStore;
    private readonly IOAuthConfigProvider _configProvider;

    public GoogleDriveClient(
        IGoogleAuthService authService,
        IAccountTokenStore accountStore,
        IOAuthConfigProvider configProvider)
    {
        ArgumentNullException.ThrowIfNull(authService);
        ArgumentNullException.ThrowIfNull(accountStore);
        ArgumentNullException.ThrowIfNull(configProvider);

        _authService = authService;
        _accountStore = accountStore;
        _configProvider = configProvider;
    }

    public async Task<(string FileId, string RevisionId)> UploadDocxAsync(
        string localPath,
        string? existingDriveFileId,
        CancellationToken ct = default)
    {
        string accountEmail = ResolveDefaultAccountEmail();
        DriveFileMetadata uploaded = await UploadDocxForAccountAsync(
            accountEmail,
            localPath,
            existingDriveFileId,
            parentFolderId: null,
            ct).ConfigureAwait(false);
        return (uploaded.FileId, uploaded.HeadRevisionId);
    }

    public async Task<string> GetHeadRevisionIdAsync(string driveFileId, CancellationToken ct = default)
    {
        string accountEmail = ResolveDefaultAccountEmail();
        DriveFileMetadata meta = await GetFileMetadataAsync(accountEmail, driveFileId, ct).ConfigureAwait(false);
        return meta.HeadRevisionId;
    }

    public Task DownloadDocxAsync(string driveFileId, string destinationPath, CancellationToken ct = default)
    {
        string accountEmail = ResolveDefaultAccountEmail();
        return DownloadFileAsync(accountEmail, driveFileId, destinationPath, ct);
    }

    public async Task<DriveFileMetadata> UploadDocxForAccountAsync(
        string accountEmail,
        string localPath,
        string? existingDriveFileId = null,
        string? parentFolderId = null,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(accountEmail);
        ArgumentException.ThrowIfNullOrWhiteSpace(localPath);

        return await ExecuteWithTranslationAsync(accountEmail, async drive =>
        {
            await using FileStream stream = File.OpenRead(localPath);
            Google.Apis.Drive.v3.Data.File? responseFile;

            if (string.IsNullOrWhiteSpace(existingDriveFileId))
            {
                var meta = new Google.Apis.Drive.v3.Data.File
                {
                    Name = Path.GetFileName(localPath),
                    MimeType = DocxMimeType,
                    Parents = string.IsNullOrWhiteSpace(parentFolderId) ? null : [parentFolderId]
                };

                FilesResource.CreateMediaUpload req = drive.Files.Create(meta, stream, DocxMimeType);
                req.Fields = FileFields;
                IUploadProgress progress = await req.UploadAsync(ct).ConfigureAwait(false);
                if (progress.Exception is not null)
                {
                    throw progress.Exception;
                }

                responseFile = req.ResponseBody;
            }
            else
            {
                var meta = new Google.Apis.Drive.v3.Data.File
                {
                    Name = Path.GetFileName(localPath)
                };

                FilesResource.UpdateMediaUpload req = drive.Files.Update(meta, existingDriveFileId, stream, DocxMimeType);
                req.Fields = FileFields;
                IUploadProgress progress = await req.UploadAsync(ct).ConfigureAwait(false);
                if (progress.Exception is not null)
                {
                    throw progress.Exception;
                }

                responseFile = req.ResponseBody;
            }

            if (responseFile is null)
            {
                throw new InvalidOperationException("Google Drive upload succeeded without returning file metadata.");
            }

            return MapMetadata(responseFile);
        }, ct).ConfigureAwait(false);
    }

    public async Task<DriveFileMetadata> GetFileMetadataAsync(
        string accountEmail,
        string driveFileId,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(accountEmail);
        ArgumentException.ThrowIfNullOrWhiteSpace(driveFileId);

        return await ExecuteWithTranslationAsync(accountEmail, async drive =>
        {
            FilesResource.GetRequest req = drive.Files.Get(driveFileId);
            req.Fields = FileFields;
            Google.Apis.Drive.v3.Data.File file = await req.ExecuteAsync(ct).ConfigureAwait(false);
            return MapMetadata(file);
        }, ct).ConfigureAwait(false);
    }

    public async Task DownloadFileAsync(
        string accountEmail,
        string driveFileId,
        string destinationPath,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(accountEmail);
        ArgumentException.ThrowIfNullOrWhiteSpace(driveFileId);
        ArgumentException.ThrowIfNullOrWhiteSpace(destinationPath);

        await ExecuteWithTranslationAsync(accountEmail, async drive =>
        {
            await DownloadAtomicAsync(
                destinationPath,
                async (fs, token) =>
                {
                    IDownloadProgress progress = await drive.Files.Get(driveFileId)
                        .DownloadAsync(fs, token)
                        .ConfigureAwait(false);
                    if (progress.Exception is not null)
                    {
                        throw progress.Exception;
                    }
                },
                ct).ConfigureAwait(false);
            return true;
        }, ct).ConfigureAwait(false);
    }

    public async Task<DriveFileMetadata> ExportGoogleDocAsDocxAsync(
        string accountEmail,
        string googleDocFileId,
        string destinationPath,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(accountEmail);
        ArgumentException.ThrowIfNullOrWhiteSpace(googleDocFileId);
        ArgumentException.ThrowIfNullOrWhiteSpace(destinationPath);

        return await ExecuteWithTranslationAsync(accountEmail, async drive =>
        {
            FilesResource.GetRequest metaReq = drive.Files.Get(googleDocFileId);
            metaReq.Fields = FileFields;
            Google.Apis.Drive.v3.Data.File meta = await metaReq.ExecuteAsync(ct).ConfigureAwait(false);

            await DownloadAtomicAsync(
                destinationPath,
                async (fs, token) =>
                {
                    IDownloadProgress progress = await drive.Files.Export(googleDocFileId, DocxMimeType)
                        .DownloadAsync(fs, token)
                        .ConfigureAwait(false);
                    if (progress.Exception is not null)
                    {
                        throw progress.Exception;
                    }
                },
                ct).ConfigureAwait(false);

            return MapMetadata(meta);
        }, ct).ConfigureAwait(false);
    }

    public async Task<DriveFileMetadata> ReplaceGoogleDocWithDocxAsync(
        string accountEmail,
        string googleDocFileId,
        string localDocxPath,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(accountEmail);
        ArgumentException.ThrowIfNullOrWhiteSpace(googleDocFileId);
        ArgumentException.ThrowIfNullOrWhiteSpace(localDocxPath);

        return await ExecuteWithTranslationAsync(accountEmail, async drive =>
        {
            await using FileStream stream = File.OpenRead(localDocxPath);
            var meta = new Google.Apis.Drive.v3.Data.File();
            FilesResource.UpdateMediaUpload req = drive.Files.Update(meta, googleDocFileId, stream, DocxMimeType);
            req.Fields = FileFields;
            IUploadProgress progress = await req.UploadAsync(ct).ConfigureAwait(false);
            if (progress.Exception is not null)
            {
                throw progress.Exception;
            }

            if (req.ResponseBody is null)
            {
                throw new InvalidOperationException("Google Drive update did not return file metadata.");
            }

            return MapMetadata(req.ResponseBody);
        }, ct).ConfigureAwait(false);
    }

    public async Task<DriveFileMetadata> CreateGoogleDocsCopyAsync(
        string accountEmail,
        string localDocxPath,
        string? title = null,
        string? parentFolderId = null,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(accountEmail);
        ArgumentException.ThrowIfNullOrWhiteSpace(localDocxPath);

        return await ExecuteWithTranslationAsync(accountEmail, async drive =>
        {
            await using FileStream stream = File.OpenRead(localDocxPath);
            var meta = new Google.Apis.Drive.v3.Data.File
            {
                Name = string.IsNullOrWhiteSpace(title)
                    ? Path.GetFileNameWithoutExtension(localDocxPath)
                    : title.Trim(),
                MimeType = GoogleDocMimeType,
                Parents = string.IsNullOrWhiteSpace(parentFolderId) ? null : [parentFolderId]
            };

            FilesResource.CreateMediaUpload req = drive.Files.Create(meta, stream, DocxMimeType);
            req.Fields = FileFields;
            IUploadProgress progress = await req.UploadAsync(ct).ConfigureAwait(false);
            if (progress.Exception is not null)
            {
                throw progress.Exception;
            }

            if (req.ResponseBody is null)
            {
                throw new InvalidOperationException("Google Docs copy creation did not return file metadata.");
            }

            return MapMetadata(req.ResponseBody);
        }, ct).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<DriveFolder>> ListFoldersAsync(string accountEmail, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(accountEmail);

        return await ExecuteWithTranslationAsync(accountEmail, async drive =>
        {
            var folders = new List<DriveFolder>();
            string? pageToken = null;
            do
            {
                FilesResource.ListRequest req = drive.Files.List();
                req.Q = $"mimeType = '{GoogleFolderMimeType}' and trashed = false";
                req.Fields = "nextPageToken, files(id, name)";
                req.PageSize = 100;
                req.PageToken = pageToken;

                Google.Apis.Drive.v3.Data.FileList list = await req.ExecuteAsync(ct).ConfigureAwait(false);
                if (list.Files is not null)
                {
                    foreach (Google.Apis.Drive.v3.Data.File f in list.Files)
                    {
                        if (!string.IsNullOrWhiteSpace(f.Id))
                        {
                            folders.Add(new DriveFolder(f.Id, f.Name ?? f.Id));
                        }
                    }
                }

                pageToken = list.NextPageToken;
            }
            while (!string.IsNullOrWhiteSpace(pageToken));

            return (IReadOnlyList<DriveFolder>)folders;
        }, ct).ConfigureAwait(false);
    }

    public async Task<string> GetStartPageTokenAsync(string accountEmail, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(accountEmail);

        return await ExecuteWithTranslationAsync(accountEmail, async drive =>
        {
            Google.Apis.Drive.v3.Data.StartPageToken token = await drive.Changes.GetStartPageToken()
                .ExecuteAsync(ct)
                .ConfigureAwait(false);
            return token.StartPageTokenValue ?? "1";
        }, ct).ConfigureAwait(false);
    }

    public async Task<(IReadOnlyList<DriveChange> Changes, string NextPageToken)> ListChangesAsync(
        string accountEmail,
        string pageToken,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(accountEmail);
        ArgumentException.ThrowIfNullOrWhiteSpace(pageToken);

        return await ExecuteWithTranslationAsync(accountEmail, async drive =>
        {
            var allChanges = new List<DriveChange>();
            string currentToken = pageToken;
            string finalToken = pageToken;

            while (true)
            {
                ChangesResource.ListRequest req = drive.Changes.List(currentToken);
                req.Fields = $"nextPageToken, newStartPageToken, changes(fileId, removed, file({FileFields}, trashed))";
                Google.Apis.Drive.v3.Data.ChangeList resp = await req.ExecuteAsync(ct).ConfigureAwait(false);

                if (resp.Changes is not null)
                {
                    foreach (Google.Apis.Drive.v3.Data.Change c in resp.Changes)
                    {
                        if (string.IsNullOrWhiteSpace(c.FileId))
                        {
                            continue;
                        }

                        bool removed = (c.Removed ?? false) || (c.File?.Trashed ?? false);
                        DriveFileMetadata? meta = c.File is null || removed ? null : MapMetadata(c.File);
                        allChanges.Add(new DriveChange(c.FileId, removed, meta));
                    }
                }

                if (!string.IsNullOrWhiteSpace(resp.NewStartPageToken))
                {
                    finalToken = resp.NewStartPageToken;
                }

                if (string.IsNullOrWhiteSpace(resp.NextPageToken))
                {
                    break;
                }

                currentToken = resp.NextPageToken;
            }

            return ((IReadOnlyList<DriveChange>)allChanges, finalToken);
        }, ct).ConfigureAwait(false);
    }

    private string ResolveDefaultAccountEmail()
    {
        IReadOnlyList<GoogleAccountRecord> accounts = _accountStore.GetAccounts();
        GoogleAccountRecord? first = accounts.FirstOrDefault(a => !a.NeedsReauth) ?? accounts.FirstOrDefault();
        return first?.Email
            ?? throw new InvalidOperationException("No Google account is currently signed in.");
    }

    private async Task<T> ExecuteWithTranslationAsync<T>(
        string accountEmail,
        Func<DriveService, Task<T>> action,
        CancellationToken ct)
    {
        try
        {
            string accessToken = await _authService.GetValidAccessTokenAsync(accountEmail, ct).ConfigureAwait(false);
            using var drive = new DriveService(new BaseClientService.Initializer
            {
                HttpClientInitializer = GoogleCredential.FromAccessToken(accessToken),
                ApplicationName = "DocuLife"
            });

            return await action(drive).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw TranslateException(ex, accountEmail);
        }
    }

    private Exception TranslateException(Exception ex, string accountEmail)
    {
        if (ex is DriveTokenRevokedException or DriveAdminBlockedException or DriveOfflineException)
        {
            return ex;
        }

        string clientId = _configProvider.GetConfig()?.ClientId ?? string.Empty;

        if (ex is GoogleApiException gex)
        {
            string reasons = string.Join(" ", gex.Error?.Errors?.Select(e => e.Reason) ?? []);
            string combined = $"{reasons} {gex.Error?.Message} {gex.Message}";

            if (gex.HttpStatusCode == HttpStatusCode.Unauthorized ||
                combined.Contains("invalid_grant", StringComparison.OrdinalIgnoreCase))
            {
                return new DriveTokenRevokedException(
                    accountEmail,
                    $"Google authorization expired or was revoked for '{accountEmail}'.",
                    ex);
            }

            if (gex.HttpStatusCode == HttpStatusCode.Forbidden && IsAdminBlockedText(combined))
            {
                return new DriveAdminBlockedException(
                    clientId,
                    SyncRules.FormatAdminBlockedMessage(clientId),
                    ex);
            }
        }

        if (ex is TokenResponseException tex)
        {
            string combined = $"{tex.Error?.Error} {tex.Error?.ErrorDescription} {tex.Message}";
            if (IsAdminBlockedText(combined))
            {
                return new DriveAdminBlockedException(
                    clientId,
                    SyncRules.FormatAdminBlockedMessage(clientId),
                    ex);
            }

            return new DriveTokenRevokedException(
                accountEmail,
                $"Google authorization failed for '{accountEmail}': {tex.Error?.ErrorDescription ?? tex.Message}",
                ex);
        }

        if (ex is HttpRequestException or SocketException or WebException)
        {
            return new DriveOfflineException("Unable to reach Google Drive.", ex);
        }

        return ex;
    }

    private static bool IsAdminBlockedText(string text) =>
        text.Contains("admin_policy_enforced", StringComparison.OrdinalIgnoreCase) ||
        text.Contains("access_denied", StringComparison.OrdinalIgnoreCase) ||
        text.Contains("org_internal", StringComparison.OrdinalIgnoreCase);

    private static DriveFileMetadata MapMetadata(Google.Apis.Drive.v3.Data.File file)
    {
        string mimeType = file.MimeType ?? DocxMimeType;
        return new DriveFileMetadata(
            FileId: file.Id ?? string.Empty,
            Name: file.Name ?? string.Empty,
            MimeType: mimeType,
            HeadRevisionId: file.HeadRevisionId ?? string.Empty,
            ModifiedUtc: file.ModifiedTimeDateTimeOffset ?? DateTimeOffset.UtcNow,
            ParentFolderId: file.Parents?.FirstOrDefault(),
            IsNativeGoogleDoc: string.Equals(mimeType, GoogleDocMimeType, StringComparison.OrdinalIgnoreCase));
    }

    private static async Task DownloadAtomicAsync(
        string destinationPath,
        Func<FileStream, CancellationToken, Task> downloadAction,
        CancellationToken ct)
    {
        string fullDest = Path.GetFullPath(destinationPath);
        string? dir = Path.GetDirectoryName(fullDest);
        if (!string.IsNullOrWhiteSpace(dir))
        {
            Directory.CreateDirectory(dir);
        }

        string tempPath = $"{fullDest}.{Guid.NewGuid():N}.tmp";
        try
        {
            await using (var fs = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true))
            {
                await downloadAction(fs, ct).ConfigureAwait(false);
                await fs.FlushAsync(ct).ConfigureAwait(false);
            }

            File.Move(tempPath, fullDest, overwrite: true);
        }
        finally
        {
            if (File.Exists(tempPath))
            {
                File.Delete(tempPath);
            }
        }
    }
}
