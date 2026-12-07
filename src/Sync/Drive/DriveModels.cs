namespace DocuLife.Sync.Drive;

public sealed record DriveFileMetadata(
    string FileId,
    string Name,
    string MimeType,
    string HeadRevisionId,
    DateTimeOffset ModifiedUtc,
    string? ParentFolderId,
    bool IsNativeGoogleDoc);

public sealed record DriveFolder(
    string FolderId,
    string Name);

public sealed record DriveChange(
    string FileId,
    bool Removed,
    DriveFileMetadata? File);
