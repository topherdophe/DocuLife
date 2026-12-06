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
        using var cmd = conn.CreateCommand();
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
                updated_utc TEXT NOT NULL
            );
            CREATE INDEX IF NOT EXISTS idx_documents_last_opened ON documents(last_opened_utc DESC);
            CREATE INDEX IF NOT EXISTS idx_documents_sync_enabled ON documents(sync_enabled);
            """;
        cmd.ExecuteNonQuery();
    }

    public void Upsert(DocumentRecord record)
    {
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO documents (
                local_path, drive_file_id, account_email, sync_enabled,
                last_synced_sha256, last_synced_revision_id, sync_state,
                is_favorite, last_opened_utc, updated_utc
            ) VALUES (
                $local_path, $drive_file_id, $account_email, $sync_enabled,
                $last_synced_sha256, $last_synced_revision_id, $sync_state,
                $is_favorite, $last_opened_utc, $updated_utc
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
                updated_utc = excluded.updated_utc;
            """;

        cmd.Parameters.AddWithValue("$local_path", record.LocalPath);
        cmd.Parameters.AddWithValue("$drive_file_id", (object?)record.DriveFileId ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$account_email", (object?)record.AccountEmail ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$sync_enabled", record.SyncEnabled ? 1 : 0);
        cmd.Parameters.AddWithValue("$last_synced_sha256", (object?)record.LastSyncedSha256 ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$last_synced_revision_id", (object?)record.LastSyncedRevisionId ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$sync_state", record.SyncState.ToString());
        cmd.Parameters.AddWithValue("$is_favorite", record.IsFavorite ? 1 : 0);
        cmd.Parameters.AddWithValue("$last_opened_utc", record.LastOpenedUtc.ToString("O"));
        cmd.Parameters.AddWithValue("$updated_utc", record.UpdatedUtc.ToString("O"));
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
        cmd.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToString("O"));
        cmd.Parameters.AddWithValue("$local_path", localPath);
        cmd.ExecuteNonQuery();
    }

    private SqliteConnection OpenConnection()
    {
        var conn = new SqliteConnection(_connectionString);
        conn.Open();
        return conn;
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

    private static DocumentRecord ReadRecord(SqliteDataReader r) => new()
    {
        LocalPath = r.GetString(0),
        DriveFileId = r.IsDBNull(1) ? null : r.GetString(1),
        AccountEmail = r.IsDBNull(2) ? null : r.GetString(2),
        SyncEnabled = r.GetInt32(3) != 0,
        LastSyncedSha256 = r.IsDBNull(4) ? null : r.GetString(4),
        LastSyncedRevisionId = r.IsDBNull(5) ? null : r.GetString(5),
        SyncState = Enum.Parse<FileSyncState>(r.GetString(6)),
        IsFavorite = r.GetInt32(7) != 0,
        LastOpenedUtc = DateTimeOffset.Parse(r.GetString(8)),
        UpdatedUtc = DateTimeOffset.Parse(r.GetString(9))
    };
}
