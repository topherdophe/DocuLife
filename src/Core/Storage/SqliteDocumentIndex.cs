using System.Globalization;
using Microsoft.Data.Sqlite;

namespace DocuLife.Core.Storage;

public enum FileSyncState
{
    LocalOnly,
    Synced,
    Pending,
    Conflict,
    Error
}

public sealed record DocumentRecord
{
    public required string LocalPath { get; init; }
    public string? DriveFileId { get; init; }
    public string? AccountEmail { get; init; }
    public bool SyncEnabled { get; init; }
    public string? LastSyncedSha256 { get; init; }
    public string? LastSyncedRevisionId { get; init; }
    public FileSyncState SyncState { get; init; } = FileSyncState.LocalOnly;
    public bool IsFavorite { get; init; }
    public DateTimeOffset LastOpenedUtc { get; init; } = DateTimeOffset.UtcNow;
    public DateTimeOffset UpdatedUtc { get; init; } = DateTimeOffset.UtcNow;
    public string? DriveFolderId { get; init; }
    public string? DriveFolderName { get; init; }
    public bool IsNativeGoogleDoc { get; init; }
    public string? LastError { get; init; }
}

public interface IDocumentIndex
{
    void Initialize();
    void Upsert(DocumentRecord record);
    DocumentRecord? GetByLocalPath(string localPath);
    IReadOnlyList<DocumentRecord> GetRecent(int limit = 25);
    IReadOnlyList<DocumentRecord> GetFavorites();
    IReadOnlyList<DocumentRecord> GetSyncEnabled();
    void SetFavorite(string localPath, bool isFavorite);
    IReadOnlyList<DocumentRecord> Search(string query);
    void Remove(string localPath);
    void MarkOpened(string localPath);
}

public sealed class SqliteDocumentIndex : IDocumentIndex
{
    private readonly string _connectionString;

    public SqliteDocumentIndex(AppPaths paths)
    {
        string? dir = Path.GetDirectoryName(paths.DatabasePath);
        if (!string.IsNullOrWhiteSpace(dir))
        {
            Directory.CreateDirectory(dir);
        }

        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = paths.DatabasePath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Cache = SqliteCacheMode.Shared
        }.ToString();
    }

    public void Initialize()
    {
        using var conn = OpenConnection();
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = """
                PRAGMA journal_mode = WAL;
                CREATE TABLE IF NOT EXISTS documents (
                    local_path TEXT PRIMARY KEY COLLATE NOCASE,
                    drive_file_id TEXT NULL,
                    account_email TEXT NULL,
                    sync_enabled INTEGER NOT NULL DEFAULT 0,
                    last_synced_sha256 TEXT NULL,
                    last_synced_revision_id TEXT NULL,
                    sync_state TEXT NOT NULL DEFAULT 'LocalOnly',
                    is_favorite INTEGER NOT NULL DEFAULT 0,
                    last_opened_utc TEXT NOT NULL,
                    updated_utc TEXT NOT NULL,
                    drive_folder_id TEXT NULL,
                    drive_folder_name TEXT NULL,
                    is_native_google_doc INTEGER NOT NULL DEFAULT 0,
                    last_error TEXT NULL
                );
                CREATE INDEX IF NOT EXISTS idx_documents_last_opened ON documents(last_opened_utc DESC);
                CREATE INDEX IF NOT EXISTS idx_documents_sync_enabled ON documents(sync_enabled);
                CREATE TABLE IF NOT EXISTS exports (
                    id TEXT PRIMARY KEY,
                    source_path TEXT NULL,
                    output_path TEXT NOT NULL,
                    file_name TEXT NOT NULL,
                    format TEXT NOT NULL,
                    byte_count INTEGER NOT NULL,
                    page_count INTEGER NOT NULL,
                    created_utc TEXT NOT NULL,
                    status TEXT NOT NULL,
                    error_message TEXT NULL
                );
                CREATE INDEX IF NOT EXISTS idx_exports_created_utc ON exports(created_utc DESC);
                """;
            cmd.ExecuteNonQuery();
        }

        EnsureDocumentColumns(conn);
    }

    public void Upsert(DocumentRecord record)
    {
        ArgumentNullException.ThrowIfNull(record);

        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO documents (
                local_path, drive_file_id, account_email, sync_enabled,
                last_synced_sha256, last_synced_revision_id, sync_state,
                is_favorite, last_opened_utc, updated_utc,
                drive_folder_id, drive_folder_name, is_native_google_doc, last_error
            ) VALUES (
                $local_path, $drive_file_id, $account_email, $sync_enabled,
                $last_synced_sha256, $last_synced_revision_id, $sync_state,
                $is_favorite, $last_opened_utc, $updated_utc,
                $drive_folder_id, $drive_folder_name, $is_native_google_doc, $last_error
            )
            ON CONFLICT(local_path) DO UPDATE SET
                drive_file_id = excluded.drive_file_id,
                account_email = excluded.account_email,
                sync_enabled = excluded.sync_enabled,
                last_synced_sha256 = excluded.last_synced_sha256,
                last_synced_revision_id = excluded.last_synced_revision_id,
                sync_state = excluded.sync_state,
                is_favorite = excluded.is_favorite,
                last_opened_utc = excluded.last_opened_utc,
                updated_utc = excluded.updated_utc,
                drive_folder_id = excluded.drive_folder_id,
                drive_folder_name = excluded.drive_folder_name,
                is_native_google_doc = excluded.is_native_google_doc,
                last_error = excluded.last_error;
            """;

        cmd.Parameters.AddWithValue("$local_path", record.LocalPath);
        cmd.Parameters.AddWithValue("$drive_file_id", (object?)record.DriveFileId ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$account_email", (object?)record.AccountEmail ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$sync_enabled", record.SyncEnabled ? 1 : 0);
        cmd.Parameters.AddWithValue("$last_synced_sha256", (object?)record.LastSyncedSha256 ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$last_synced_revision_id", (object?)record.LastSyncedRevisionId ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$sync_state", record.SyncState.ToString());
        cmd.Parameters.AddWithValue("$is_favorite", record.IsFavorite ? 1 : 0);
        cmd.Parameters.AddWithValue("$last_opened_utc", record.LastOpenedUtc.ToString("O", CultureInfo.InvariantCulture));
        cmd.Parameters.AddWithValue("$updated_utc", record.UpdatedUtc.ToString("O", CultureInfo.InvariantCulture));
        cmd.Parameters.AddWithValue("$drive_folder_id", (object?)record.DriveFolderId ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$drive_folder_name", (object?)record.DriveFolderName ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$is_native_google_doc", record.IsNativeGoogleDoc ? 1 : 0);
        cmd.Parameters.AddWithValue("$last_error", (object?)record.LastError ?? DBNull.Value);
        cmd.ExecuteNonQuery();
    }

    public DocumentRecord? GetByLocalPath(string localPath)
    {
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT * FROM documents WHERE local_path = $local_path LIMIT 1;";
        cmd.Parameters.AddWithValue("$local_path", localPath);
        using var reader = cmd.ExecuteReader();
        return reader.Read() ? ReadRecord(reader) : null;
    }

    public IReadOnlyList<DocumentRecord> GetRecent(int limit = 25)
    {
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT * FROM documents ORDER BY last_opened_utc DESC LIMIT $limit;";
        cmd.Parameters.AddWithValue("$limit", limit);
        return ReadAll(cmd);
    }

    public IReadOnlyList<DocumentRecord> GetFavorites()
    {
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT * FROM documents WHERE is_favorite = 1 ORDER BY last_opened_utc DESC;";
        return ReadAll(cmd);
    }

    public IReadOnlyList<DocumentRecord> GetSyncEnabled()
    {
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT * FROM documents WHERE sync_enabled = 1 ORDER BY updated_utc DESC;";
        return ReadAll(cmd);
    }

    public void SetFavorite(string localPath, bool isFavorite)
    {
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "UPDATE documents SET is_favorite = $fav, updated_utc = $now WHERE local_path = $local_path;";
        cmd.Parameters.AddWithValue("$fav", isFavorite ? 1 : 0);
        cmd.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture));
        cmd.Parameters.AddWithValue("$local_path", localPath);
        cmd.ExecuteNonQuery();
    }

    public IReadOnlyList<DocumentRecord> Search(string query)
    {
        if (string.IsNullOrWhiteSpace(query))
        {
            return GetRecent();
        }

        string escaped = query.Trim()
            .Replace("\\", "\\\\", StringComparison.Ordinal)
            .Replace("%", "\\%", StringComparison.Ordinal)
            .Replace("_", "\\_", StringComparison.Ordinal);

        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT * FROM documents
            WHERE local_path LIKE $pattern ESCAPE '\'
               OR COALESCE(drive_folder_name, '') LIKE $pattern ESCAPE '\'
               OR COALESCE(account_email, '') LIKE $pattern ESCAPE '\'
            ORDER BY last_opened_utc DESC;
            """;
        cmd.Parameters.AddWithValue("$pattern", $"%{escaped}%");
        return ReadAll(cmd);
    }

    public void Remove(string localPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(localPath);

        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "DELETE FROM documents WHERE local_path = $local_path;";
        cmd.Parameters.AddWithValue("$local_path", localPath);
        cmd.ExecuteNonQuery();
    }

    public void MarkOpened(string localPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(localPath);

        string now = DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture);
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO documents (
                local_path, sync_state, last_opened_utc, updated_utc
            ) VALUES (
                $local_path, 'LocalOnly', $now, $now
            )
            ON CONFLICT(local_path) DO UPDATE SET
                last_opened_utc = excluded.last_opened_utc,
                updated_utc = excluded.updated_utc;
            """;
        cmd.Parameters.AddWithValue("$local_path", localPath);
        cmd.Parameters.AddWithValue("$now", now);
        cmd.ExecuteNonQuery();
    }

    private SqliteConnection OpenConnection()
    {
        var conn = new SqliteConnection(_connectionString);
        conn.Open();
        using var pragma = conn.CreateCommand();
        pragma.CommandText = "PRAGMA busy_timeout = 5000;";
        pragma.ExecuteNonQuery();
        return conn;
    }

    private static void EnsureDocumentColumns(SqliteConnection conn)
    {
        var existingColumns = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using (var infoCmd = conn.CreateCommand())
        {
            infoCmd.CommandText = "PRAGMA table_info(documents);";
            using var reader = infoCmd.ExecuteReader();
            int nameOrd = reader.GetOrdinal("name");
            while (reader.Read())
            {
                existingColumns.Add(reader.GetString(nameOrd));
            }
        }

        (string Name, string Definition)[] migrations =
        [
            ("drive_folder_id", "TEXT NULL"),
            ("drive_folder_name", "TEXT NULL"),
            ("is_native_google_doc", "INTEGER NOT NULL DEFAULT 0"),
            ("last_error", "TEXT NULL")
        ];

        foreach (var (name, definition) in migrations)
        {
            if (existingColumns.Contains(name))
            {
                continue;
            }

            using var alterCmd = conn.CreateCommand();
            alterCmd.CommandText = $"ALTER TABLE documents ADD COLUMN {name} {definition};";
            alterCmd.ExecuteNonQuery();
        }
    }

    private static List<DocumentRecord> ReadAll(SqliteCommand cmd)
    {
        var list = new List<DocumentRecord>();
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            list.Add(ReadRecord(reader));
        }

        return list;
    }

    private static DocumentRecord ReadRecord(SqliteDataReader r)
    {
        int localPathOrd = r.GetOrdinal("local_path");
        int driveFileIdOrd = r.GetOrdinal("drive_file_id");
        int accountEmailOrd = r.GetOrdinal("account_email");
        int syncEnabledOrd = r.GetOrdinal("sync_enabled");
        int lastSyncedShaOrd = r.GetOrdinal("last_synced_sha256");
        int lastSyncedRevOrd = r.GetOrdinal("last_synced_revision_id");
        int syncStateOrd = r.GetOrdinal("sync_state");
        int isFavoriteOrd = r.GetOrdinal("is_favorite");
        int lastOpenedOrd = r.GetOrdinal("last_opened_utc");
        int updatedOrd = r.GetOrdinal("updated_utc");
        int driveFolderIdOrd = r.GetOrdinal("drive_folder_id");
        int driveFolderNameOrd = r.GetOrdinal("drive_folder_name");
        int isNativeGoogleDocOrd = r.GetOrdinal("is_native_google_doc");
        int lastErrorOrd = r.GetOrdinal("last_error");

        return new DocumentRecord
        {
            LocalPath = r.GetString(localPathOrd),
            DriveFileId = r.IsDBNull(driveFileIdOrd) ? null : r.GetString(driveFileIdOrd),
            AccountEmail = r.IsDBNull(accountEmailOrd) ? null : r.GetString(accountEmailOrd),
            SyncEnabled = r.GetInt32(syncEnabledOrd) != 0,
            LastSyncedSha256 = r.IsDBNull(lastSyncedShaOrd) ? null : r.GetString(lastSyncedShaOrd),
            LastSyncedRevisionId = r.IsDBNull(lastSyncedRevOrd) ? null : r.GetString(lastSyncedRevOrd),
            SyncState = Enum.Parse<FileSyncState>(r.GetString(syncStateOrd)),
            IsFavorite = r.GetInt32(isFavoriteOrd) != 0,
            LastOpenedUtc = DateTimeOffset.Parse(r.GetString(lastOpenedOrd), CultureInfo.InvariantCulture),
            UpdatedUtc = DateTimeOffset.Parse(r.GetString(updatedOrd), CultureInfo.InvariantCulture),
            DriveFolderId = r.IsDBNull(driveFolderIdOrd) ? null : r.GetString(driveFolderIdOrd),
            DriveFolderName = r.IsDBNull(driveFolderNameOrd) ? null : r.GetString(driveFolderNameOrd),
            IsNativeGoogleDoc = r.GetInt32(isNativeGoogleDocOrd) != 0,
            LastError = r.IsDBNull(lastErrorOrd) ? null : r.GetString(lastErrorOrd)
        };
    }
}
