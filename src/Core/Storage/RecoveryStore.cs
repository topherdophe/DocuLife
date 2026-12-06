using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using System.Security.Cryptography;
using System.Text.Json;

namespace DocuLife.Core.Storage;

public sealed record RecoveryEntry(
    string TabId,
    string? OriginalPath,
    string DisplayName,
    DateTimeOffset SavedUtc,
    string RecoveryFilePath,
    string Sha256);

public interface IRecoveryStore
{
    Task<RecoveryEntry> SaveRecoveryAsync(
        string tabId,
        string? originalPath,
        string displayName,
        ReadOnlyMemory<byte> docxBytes,
        CancellationToken ct = default);

    Task ClearRecoveryAsync(string tabId, CancellationToken ct = default);

    IReadOnlyList<RecoveryEntry> GetPendingRecoveries();

    Task<byte[]> ReadRecoveryBytesAsync(string tabId, CancellationToken ct = default);
}

public sealed class RecoveryStore : IRecoveryStore
{
    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        WriteIndented = true
    };

    private readonly string _recoveryDirectory;
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _locks = new(StringComparer.Ordinal);

    public RecoveryStore(AppPaths paths)
    {
        ArgumentNullException.ThrowIfNull(paths);
        _recoveryDirectory = paths.RecoveryDirectory;
    }

    public async Task<RecoveryEntry> SaveRecoveryAsync(
        string tabId,
        string? originalPath,
        string displayName,
        ReadOnlyMemory<byte> docxBytes,
        CancellationToken ct = default)
    {
        ValidateTabId(tabId);
        ArgumentException.ThrowIfNullOrWhiteSpace(displayName);

        var gate = _locks.GetOrAdd(tabId, static _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            Directory.CreateDirectory(_recoveryDirectory);

            string docxPath = GetDocxPath(tabId);
            string docxTempPath = docxPath + ".tmp";
            await WriteAllBytesAsync(docxTempPath, docxBytes, ct).ConfigureAwait(false);
            File.Move(docxTempPath, docxPath, overwrite: true);

            string sha256 = Convert.ToHexString(SHA256.HashData(docxBytes.Span)).ToLowerInvariant();
            var entry = new RecoveryEntry(
                TabId: tabId,
                OriginalPath: originalPath,
                DisplayName: displayName,
                SavedUtc: DateTimeOffset.UtcNow,
                RecoveryFilePath: docxPath,
                Sha256: sha256);

            string metaPath = GetMetaPath(tabId);
            string metaTempPath = metaPath + ".tmp";
            string json = JsonSerializer.Serialize(entry, SerializerOptions);
            await File.WriteAllTextAsync(metaTempPath, json, ct).ConfigureAwait(false);
            File.Move(metaTempPath, metaPath, overwrite: true);

            return entry;
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task ClearRecoveryAsync(string tabId, CancellationToken ct = default)
    {
        ValidateTabId(tabId);

        var gate = _locks.GetOrAdd(tabId, static _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            string docxPath = GetDocxPath(tabId);
            string metaPath = GetMetaPath(tabId);
            DeleteIfExists(metaPath);
            DeleteIfExists(metaPath + ".tmp");
            DeleteIfExists(docxPath);
            DeleteIfExists(docxPath + ".tmp");
        }
        finally
        {
            gate.Release();
        }
    }

    public IReadOnlyList<RecoveryEntry> GetPendingRecoveries()
    {
        if (!Directory.Exists(_recoveryDirectory))
        {
            return [];
        }

        string recoveryDirFull = Path.GetFullPath(_recoveryDirectory)
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
            + Path.DirectorySeparatorChar;
        StringComparison pathComparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;

        var entries = new List<RecoveryEntry>();
        foreach (string metaFile in Directory.EnumerateFiles(_recoveryDirectory, "*.meta.json", SearchOption.TopDirectoryOnly))
        {
            string fileName = Path.GetFileName(metaFile);
            const string metaSuffix = ".meta.json";
            string tabIdKey = fileName.EndsWith(metaSuffix, StringComparison.OrdinalIgnoreCase)
                ? fileName[..^metaSuffix.Length]
                : Path.GetFileNameWithoutExtension(metaFile);

            var gate = _locks.GetOrAdd(tabIdKey, static _ => new SemaphoreSlim(1, 1));
            gate.Wait();
            try
            {
                if (!File.Exists(metaFile))
                {
                    continue;
                }

                string json = File.ReadAllText(metaFile);
                var entry = JsonSerializer.Deserialize<RecoveryEntry>(json, SerializerOptions);
                if (entry is null ||
                    !IsValidTabId(entry.TabId) ||
                    string.IsNullOrWhiteSpace(entry.RecoveryFilePath))
                {
                    continue;
                }

                string recoveryFileFull = Path.GetFullPath(entry.RecoveryFilePath);
                if (!recoveryFileFull.StartsWith(recoveryDirFull, pathComparison))
                {
                    continue;
                }

                if (File.Exists(recoveryFileFull))
                {
                    entries.Add(entry);
                }
            }
            catch (Exception ex) when (ex is JsonException or IOException or ArgumentException or NotSupportedException)
            {
                // Skip malformed, escaping, or concurrently deleted/modified recovery entries rather than failing startup.
            }
            finally
            {
                gate.Release();
            }
        }

        entries.Sort(static (a, b) => b.SavedUtc.CompareTo(a.SavedUtc));
        return entries;
    }

    public async Task<byte[]> ReadRecoveryBytesAsync(string tabId, CancellationToken ct = default)
    {
        ValidateTabId(tabId);

        var gate = _locks.GetOrAdd(tabId, static _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            string docxPath = GetDocxPath(tabId);
            if (!File.Exists(docxPath))
            {
                throw new FileNotFoundException($"Recovery file for tab '{tabId}' was not found.", docxPath);
            }

            return await File.ReadAllBytesAsync(docxPath, ct).ConfigureAwait(false);
        }
        finally
        {
            gate.Release();
        }
    }

    private string GetDocxPath(string tabId) => Path.Combine(_recoveryDirectory, $"{tabId}.recovery.docx");

    private string GetMetaPath(string tabId) => Path.Combine(_recoveryDirectory, $"{tabId}.meta.json");

    private static async Task WriteAllBytesAsync(string path, ReadOnlyMemory<byte> bytes, CancellationToken ct)
    {
        await using var stream = new FileStream(
            path,
            FileMode.Create,
            FileAccess.Write,
            FileShare.None,
            bufferSize: 81920,
            useAsync: true);
        await stream.WriteAsync(bytes, ct).ConfigureAwait(false);
        await stream.FlushAsync(ct).ConfigureAwait(false);
    }

    private static void DeleteIfExists(string path)
    {
        if (File.Exists(path))
        {
            File.Delete(path);
        }
    }

    private static bool IsValidTabId([NotNullWhen(true)] string? tabId)
    {
        if (string.IsNullOrWhiteSpace(tabId))
        {
            return false;
        }

        return !tabId.Contains("..", StringComparison.Ordinal) &&
               tabId.IndexOfAny(['/', '\\']) < 0 &&
               tabId.IndexOfAny(Path.GetInvalidFileNameChars()) < 0;
    }

    private static void ValidateTabId(string tabId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tabId);
        if (!IsValidTabId(tabId))
        {
            throw new ArgumentException("Invalid tab identifier.", nameof(tabId));
        }
    }
}
