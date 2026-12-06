using System.Globalization;
using Microsoft.Data.Sqlite;

namespace DocuLife.Core.Export;

public interface IExportHistoryStore
{
    void Initialize();
    void Record(ExportRecord record);
    IReadOnlyList<ExportRecord> GetRecent(int limit = 50);
    void Remove(string id);
    void Clear();
}

public sealed class SqliteExportHistoryStore : IExportHistoryStore
{
    private readonly string _connectionString;
    private readonly Lock _initLock = new();
    private bool _initialized;

    public SqliteExportHistoryStore(AppPaths paths)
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

    public void Initialize()
    {
        lock (_initLock)
        {
            using var conn = OpenConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                PRAGMA journal_mode = WAL;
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
            _initialized = true;
        }
    }

    public void Record(ExportRecord record)
    {
        ArgumentNullException.ThrowIfNull(record);
        EnsureInitialized();

        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO exports (
                id, source_path, output_path, file_name, format,
                byte_count, page_count, created_utc, status, error_message
            ) VALUES (
                $id, $source_path, $output_path, $file_name, $format,
                $byte_count, $page_count, $created_utc, $status, $error_message
            )
            ON CONFLICT(id) DO UPDATE SET
                source_path = excluded.source_path,
                output_path = excluded.output_path,
                file_name = excluded.file_name,
                format = excluded.format,
                byte_count = excluded.byte_count,
                page_count = excluded.page_count,
                created_utc = excluded.created_utc,
                status = excluded.status,
                error_message = excluded.error_message;
            """;

        cmd.Parameters.AddWithValue("$id", record.Id);
        cmd.Parameters.AddWithValue("$source_path", (object?)record.SourcePath ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$output_path", record.OutputPath);
        cmd.Parameters.AddWithValue("$file_name", record.FileName);
        cmd.Parameters.AddWithValue("$format", record.Format.ToString());
        cmd.Parameters.AddWithValue("$byte_count", record.ByteCount);
        cmd.Parameters.AddWithValue("$page_count", record.PageCount);
        cmd.Parameters.AddWithValue("$created_utc", record.CreatedUtc.ToString("O", CultureInfo.InvariantCulture));
        cmd.Parameters.AddWithValue("$status", record.Status);
        cmd.Parameters.AddWithValue("$error_message", (object?)record.ErrorMessage ?? DBNull.Value);
        cmd.ExecuteNonQuery();
    }

    public IReadOnlyList<ExportRecord> GetRecent(int limit = 50)
    {
        if (limit <= 0)
        {
            return [];
        }

        EnsureInitialized();

        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT * FROM exports ORDER BY created_utc DESC, rowid DESC LIMIT $limit;";
        cmd.Parameters.AddWithValue("$limit", limit);

        var list = new List<ExportRecord>();
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            list.Add(ReadRecord(reader));
        }

        return list;
    }

    public void Remove(string id)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        EnsureInitialized();

        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "DELETE FROM exports WHERE id = $id;";
        cmd.Parameters.AddWithValue("$id", id);
        cmd.ExecuteNonQuery();
    }

    public void Clear()
    {
        EnsureInitialized();

        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "DELETE FROM exports;";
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

    private static ExportRecord ReadRecord(SqliteDataReader r)
    {
        int idOrd = r.GetOrdinal("id");
        int sourcePathOrd = r.GetOrdinal("source_path");
        int outputPathOrd = r.GetOrdinal("output_path");
        int fileNameOrd = r.GetOrdinal("file_name");
        int formatOrd = r.GetOrdinal("format");
        int byteCountOrd = r.GetOrdinal("byte_count");
        int pageCountOrd = r.GetOrdinal("page_count");
        int createdUtcOrd = r.GetOrdinal("created_utc");
        int statusOrd = r.GetOrdinal("status");
        int errorMessageOrd = r.GetOrdinal("error_message");

        return new ExportRecord(
            Id: r.GetString(idOrd),
            SourcePath: r.IsDBNull(sourcePathOrd) ? null : r.GetString(sourcePathOrd),
            OutputPath: r.GetString(outputPathOrd),
            FileName: r.GetString(fileNameOrd),
            Format: Enum.Parse<ExportFormat>(r.GetString(formatOrd), ignoreCase: true),
            ByteCount: r.GetInt64(byteCountOrd),
            PageCount: r.GetInt32(pageCountOrd),
            CreatedUtc: DateTimeOffset.Parse(r.GetString(createdUtcOrd), CultureInfo.InvariantCulture),
            Status: r.GetString(statusOrd),
            ErrorMessage: r.IsDBNull(errorMessageOrd) ? null : r.GetString(errorMessageOrd));
    }
}
