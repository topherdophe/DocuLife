using DocuLife.Sync.Auth;
using DocuLife.Sync.Drive;
using DocuLife.Sync.Engine;
using Microsoft.Extensions.DependencyInjection;

namespace DocuLife.Sync;

public enum SyncAction
{
    None,
    Upload,
    Download,
    ConflictKeepBoth
}

public static class SyncRules
{
    public const string DriveFileScope = "https://www.googleapis.com/auth/drive.file";

    public static SyncAction Decide(bool localChanged, bool remoteChanged) => (localChanged, remoteChanged) switch
    {
        (false, false) => SyncAction.None,
        (true, false) => SyncAction.Upload,
        (false, true) => SyncAction.Download,
        (true, true) => SyncAction.ConflictKeepBoth
    };

    public static string BuildConflictFileName(string fileName, DateOnly conflictDate)
    {
        string stem = Path.GetFileNameWithoutExtension(fileName);
        string ext = Path.GetExtension(fileName);
        return $"{stem} (Google copy {conflictDate:yyyy-MM-dd}){ext}";
    }

    public static string FormatAdminBlockedMessage(string oauthClientId) =>
        $"Your organisation blocks Drive access for this app. Editing still works on this PC. (OAuth Client ID: {oauthClientId})";
}

public interface IDriveClient
{
    Task<(string FileId, string RevisionId)> UploadDocxAsync(
        string localPath,
        string? existingDriveFileId,
        CancellationToken ct = default);

    Task<string> GetHeadRevisionIdAsync(string driveFileId, CancellationToken ct = default);

    Task DownloadDocxAsync(string driveFileId, string destinationPath, CancellationToken ct = default);
}

public interface IGoogleDriveClient : IDriveClient
{
    Task<DriveFileMetadata> UploadDocxForAccountAsync(
        string accountEmail,
        string localPath,
        string? existingDriveFileId = null,
        string? parentFolderId = null,
        CancellationToken ct = default);

    Task<DriveFileMetadata> GetFileMetadataAsync(
        string accountEmail,
        string driveFileId,
        CancellationToken ct = default);

    Task DownloadFileAsync(
        string accountEmail,
        string driveFileId,
        string destinationPath,
        CancellationToken ct = default);

    Task<DriveFileMetadata> ExportGoogleDocAsDocxAsync(
        string accountEmail,
        string googleDocFileId,
        string destinationPath,
        CancellationToken ct = default);

    Task<DriveFileMetadata> ReplaceGoogleDocWithDocxAsync(
        string accountEmail,
        string googleDocFileId,
        string localDocxPath,
        CancellationToken ct = default);

    Task<DriveFileMetadata> CreateGoogleDocsCopyAsync(
        string accountEmail,
        string localDocxPath,
        string? title = null,
        string? parentFolderId = null,
        CancellationToken ct = default);

    Task<IReadOnlyList<DriveFolder>> ListFoldersAsync(
        string accountEmail,
        CancellationToken ct = default);

    Task<string> GetStartPageTokenAsync(
        string accountEmail,
        CancellationToken ct = default);

    Task<(IReadOnlyList<DriveChange> Changes, string NextPageToken)> ListChangesAsync(
        string accountEmail,
        string pageToken,
        CancellationToken ct = default);
}

public static class SyncServiceCollectionExtensions
{
    public static IServiceCollection AddDocuLifeSync(this IServiceCollection services)
    {
        services.AddSingleton<ITokenProtector, DpapiTokenProtector>();
        services.AddSingleton<IAccountTokenStore, DpapiAccountTokenStore>();
        services.AddSingleton<IOAuthConfigProvider, DefaultOAuthConfigProvider>();
        services.AddSingleton<IGoogleAuthService, GoogleAuthService>();
        services.AddSingleton<IDrivePickerService, DrivePickerService>();
        services.AddSingleton<IGoogleDriveClient, GoogleDriveClient>();
        services.AddSingleton<IDriveClient>(sp => sp.GetRequiredService<IGoogleDriveClient>());
        services.AddSingleton<ISyncQueueStore, SqliteSyncQueueStore>();
        services.AddSingleton<INetworkStatusProvider, SystemNetworkStatusProvider>();
        services.AddSingleton<ISyncEngine, SyncEngine>();
        return services;
    }
}
