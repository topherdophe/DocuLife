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

public static class SyncServiceCollectionExtensions
{
    public static IServiceCollection AddDocuLifeSync(this IServiceCollection services)
    {
        return services;
    }
}
