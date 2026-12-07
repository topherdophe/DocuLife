using System.Globalization;
using DocuLife.Core;
using Microsoft.Data.Sqlite;

namespace DocuLife.Sync.Engine;

public sealed record SyncQueueItem(
    long Id,
    string LocalPath,
    string AccountEmail,
    string Operation,
    int RetryCount,
    DateTimeOffset NextRetryUtc,
    string? LastError,
    DateTimeOffset CreatedUtc);

public interface ISyncQueueStore
{
    void Initialize();
    void Enqueue(string localPath, string accountEmail, string operation = "Upload", string? lastError = null);
    IReadOnlyList<SyncQueueItem> GetDueItems(DateTimeOffset? nowUtc = null);
    IReadOnlyList<SyncQueueItem> GetAll();
    void MarkSucceeded(long id);
    void MarkRetryFailed(long id, string error, DateTimeOffset? nowUtc = null);
    void RemoveByPath(string localPath);
    string? GetChangePageToken(string accountEmail);
    void SetChangePageToken(string accountEmail, string pageToken);
}

public sealed class SqliteSyncQueueStore : ISyncQueueStore
{
    private static readonly int[] BackoffScheduleSeconds = [5, 15, 45, 120, 300];

    private readonly string _connectionString;
    private readonly Lock _initLock = new();
    private bool _initialized;

    public SqliteSyncQueueStore(AppPaths paths)
    {
        ArgumentNullException.ThrowIfNull(paths);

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

    public static TimeSpan GetBackoffDelay(int retryCount)
    {
        int index = Math.Clamp(retryCount, 0, BackoffScheduleSeconds.Length - 1);
        return TimeSpan.FromSeconds(BackoffScheduleSeconds[index]);
    }

    public void Initialize()
    {
        lock (_initLock)
        {
            using var conn = OpenConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                PRAGMA journal_mode = WAL;
                CREATE TABLE IF NOT EXISTS sync_queue (
                    id INTEGER PRIMARY KEY AUTOINCREMENT,
                    local_path TEXT NOT NULL COLLATE NOCASE,
                    account_email TEXT NOT NULL,
                    operation TEXT NOT NULL,
                    retry_count INTEGER NOT NULL DEFAULT 0,
                    next_retry_utc TEXT NOT NULL,
                    last_error TEXT NULL,
                    created_utc TEXT NOT NULL,
                    UNIQUE(local_path, operation)
                );
                CREATE INDEX IF NOT EXISTS idx_sync_queue_next_retry ON sync_queue(next_retry_utc);
                CREATE TABLE IF NOT EXISTS sync_state (
                    account_email TEXT PRIMARY KEY COLLATE NOCASE,
                    change_page_token TEXT NOT NULL,
                    updated_utc TEXT NOT NULL
                );
                """;
            cmd.ExecuteNonQuery();
            _initialized = true;
        }
    }

    public void Enqueue(string localPath, string accountEmail, string operation = "Upload", string? lastError = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(localPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(accountEmail);
        ArgumentException.ThrowIfNullOrWhiteSpace(operation);

        EnsureInitialized();
        string now = DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture);

        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO sync_queue (
                local_path, account_email, operation, retry_count, next_retry_utc, last_error, created_utc
            ) VALUES (
                $local_path, $account_email, $operation, 0, $now, $last_error, $now
            )
            ON CONFLICT(local_path, operation) DO UPDATE SET
                account_email = excluded.account_email,
                retry_count = 0,
                next_retry_utc = excluded.next_retry_utc,
                last_error = excluded.last_error;
            """;

        cmd.Parameters.AddWithValue("$local_path", localPath);
        cmd.Parameters.AddWithValue("$account_email", accountEmail);
        cmd.Parameters.AddWithValue("$operation", operation);
        cmd.Parameters.AddWithValue("$now", now);
        cmd.Parameters.AddWithValue("$last_error", (object?)lastError ?? DBNull.Value);
        cmd.ExecuteNonQuery();
    }

    public IReadOnlyList<SyncQueueItem> GetDueItems(DateTimeOffset? nowUtc = null)
    {
        EnsureInitialized();
        DateTimeOffset now = nowUtc ?? DateTimeOffset.UtcNow;

        var items = new List<SyncQueueItem>();
        foreach (SyncQueueItem item in GetAll())
        {
            if (item.NextRetryUtc <= now)
            {
                items.Add(item);
            }
        }

        return items;
    }

    public IReadOnlyList<SyncQueueItem> GetAll()
    {
        EnsureInitialized();

        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT * FROM sync_queue ORDER BY created_utc ASC, id ASC;";

        var list = new List<SyncQueueItem>();
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            list.Add(ReadItem(reader));
        }

        return list;
    }

    public void MarkSucceeded(long id)
    {
        EnsureInitialized();

        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "DELETE FROM sync_queue WHERE id = $id;";
        cmd.Parameters.AddWithValue("$id", id);
        cmd.ExecuteNonQuery();
    }

    public void MarkRetryFailed(long id, string error, DateTimeOffset? nowUtc = null)
    {
        EnsureInitialized();
        DateTimeOffset now = nowUtc ?? DateTimeOffset.UtcNow;

        using var conn = OpenConnection();
        int currentRetryCount;
        using (var getCmd = conn.CreateCommand())
        {
            getCmd.CommandText = "SELECT retry_count FROM sync_queue WHERE id = $id LIMIT 1;";
            getCmd.Parameters.AddWithValue("$id", id);
            object? scalar = getCmd.ExecuteScalar();
            if (scalar is null || scalar is DBNull)
            {
                return;
            }

            currentRetryCount = Convert.ToInt32(scalar, CultureInfo.InvariantCulture);
        }

        TimeSpan delay = GetBackoffDelay(currentRetryCount);
        DateTimeOffset nextRetry = now + delay;

        using var updateCmd = conn.CreateCommand();
        updateCmd.CommandText = """
            UPDATE sync_queue
            SET retry_count = $retry_count,
                next_retry_utc = $next_retry_utc,
                last_error = $last_error
            WHERE id = $id;
            """;
        updateCmd.Parameters.AddWithValue("$retry_count", currentRetryCount + 1);
        updateCmd.Parameters.AddWithValue("$next_retry_utc", nextRetry.ToString("O", CultureInfo.InvariantCulture));
        updateCmd.Parameters.AddWithValue("$last_error", error);
        updateCmd.Parameters.AddWithValue("$id", id);
        updateCmd.ExecuteNonQuery();
    }

    public void RemoveByPath(string localPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(localPath);
        EnsureInitialized();

        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "DELETE FROM sync_queue WHERE local_path = $local_path;";
        cmd.Parameters.AddWithValue("$local_path", localPath);
        cmd.ExecuteNonQuery();
    }

    public string? GetChangePageToken(string accountEmail)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(accountEmail);
        EnsureInitialized();

        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT change_page_token FROM sync_state WHERE account_email = $account_email LIMIT 1;";
        cmd.Parameters.AddWithValue("$account_email", accountEmail.Trim());
        object? result = cmd.ExecuteScalar();
        return result is string token ? token : null;
    }

    public void SetChangePageToken(string accountEmail, string pageToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(accountEmail);
        ArgumentException.ThrowIfNullOrWhiteSpace(pageToken);
        EnsureInitialized();

        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO sync_state (account_email, change_page_token, updated_utc)
            VALUES ($account_email, $page_token, $now)
            ON CONFLICT(account_email) DO UPDATE SET
                change_page_token = excluded.change_page_token,
                updated_utc = excluded.updated_utc;
            """;
        cmd.Parameters.AddWithValue("$account_email", accountEmail.Trim());
        cmd.Parameters.AddWithValue("$page_token", pageToken);
        cmd.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture));
        cmd.ExecuteNonQuery();
    }

    private void EnsureInitialized()
    {
        if (!_initialized)
        {
            Initialize();
        }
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

    private static SyncQueueItem ReadItem(SqliteDataReader r)
    {
        int idOrd = r.GetOrdinal("id");
        int pathOrd = r.GetOrdinal("local_path");
        int emailOrd = r.GetOrdinal("account_email");
        int opOrd = r.GetOrdinal("operation");
        int retryOrd = r.GetOrdinal("retry_count");
        int nextRetryOrd = r.GetOrdinal("next_retry_utc");
        int errOrd = r.GetOrdinal("last_error");
        int createdOrd = r.GetOrdinal("created_utc");

        return new SyncQueueItem(
            Id: r.GetInt64(idOrd),
            LocalPath: r.GetString(pathOrd),
            AccountEmail: r.GetString(emailOrd),
            Operation: r.GetString(opOrd),
            RetryCount: r.GetInt32(retryOrd),
            NextRetryUtc: DateTimeOffset.Parse(r.GetString(nextRetryOrd), CultureInfo.InvariantCulture),
            LastError: r.IsDBNull(errOrd) ? null : r.GetString(errOrd),
            CreatedUtc: DateTimeOffset.Parse(r.GetString(createdOrd), CultureInfo.InvariantCulture));
    }
}
