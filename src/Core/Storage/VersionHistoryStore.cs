using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace DocuLife.Core.Storage;

public sealed record DocumentVersionInfo(
    string VersionId,
    string LocalPath,
    DateTimeOffset CreatedUtc,
    string Sha256,
    long ByteLength,
    string Reason);

public interface IVersionHistoryStore
{
    Task<DocumentVersionInfo> SaveVersionAsync(
        string localPath,
        ReadOnlyMemory<byte> docxBytes,
        string reason,
        CancellationToken ct = default);

    IReadOnlyList<DocumentVersionInfo> GetVersions(string localPath);

    Task<byte[]> ReadVersionAsync(
        string localPath,
        string versionId,
        CancellationToken ct = default);

    Task<DocumentVersionInfo> RestoreVersionAsync(
        string localPath,
        string versionId,
        CancellationToken ct = default);
}

public sealed class VersionHistoryStore : IVersionHistoryStore
{
    public const int MaxVersionsPerDocument = 20;

    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        WriteIndented = true
    };

    private static long _lastUtcTicks;

    private readonly string _versionsDirectory;
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _locks = new(StringComparer.Ordinal);

    public VersionHistoryStore(AppPaths paths)
    {
        ArgumentNullException.ThrowIfNull(paths);
        _versionsDirectory = paths.VersionsDirectory;
    }

    public async Task<DocumentVersionInfo> SaveVersionAsync(
        string localPath,
        ReadOnlyMemory<byte> docxBytes,
        string reason,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(localPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(reason);

        string pathKey = ComputePathKey(localPath);
        var gate = _locks.GetOrAdd(pathKey, static _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            return await SaveVersionCoreAsync(pathKey, localPath, docxBytes, reason, ct).ConfigureAwait(false);
        }
        finally
        {
            gate.Release();
        }
    }

    public IReadOnlyList<DocumentVersionInfo> GetVersions(string localPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(localPath);

        string pathKey = ComputePathKey(localPath);
        var gate = _locks.GetOrAdd(pathKey, static _ => new SemaphoreSlim(1, 1));
        gate.Wait();
        try
        {
            string docDir = Path.Combine(_versionsDirectory, pathKey);
            if (!Directory.Exists(docDir))
            {
                return [];
            }

            return LoadVersionsUnlocked(docDir);
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task<byte[]> ReadVersionAsync(
        string localPath,
        string versionId,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(localPath);
        ValidateVersionId(versionId);

        string pathKey = ComputePathKey(localPath);
        var gate = _locks.GetOrAdd(pathKey, static _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            string docDir = Path.Combine(_versionsDirectory, pathKey);
            string docxPath = Path.Combine(docDir, $"{versionId}.docx");
            if (!File.Exists(docxPath))
            {
                throw new FileNotFoundException($"Version '{versionId}' was not found for '{localPath}'.", docxPath);
            }

            return await File.ReadAllBytesAsync(docxPath, ct).ConfigureAwait(false);
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task<DocumentVersionInfo> RestoreVersionAsync(
        string localPath,
        string versionId,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(localPath);
        ValidateVersionId(versionId);

        string pathKey = ComputePathKey(localPath);
        var gate = _locks.GetOrAdd(pathKey, static _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            string docDir = Path.Combine(_versionsDirectory, pathKey);
            string docxPath = Path.Combine(docDir, $"{versionId}.docx");
            string metaPath = Path.Combine(docDir, $"{versionId}.json");
            if (!File.Exists(docxPath) || !File.Exists(metaPath))
            {
                throw new FileNotFoundException($"Version '{versionId}' was not found for '{localPath}'.", docxPath);
            }

            byte[] versionBytes = await File.ReadAllBytesAsync(docxPath, ct).ConfigureAwait(false);
            string metaJson = await File.ReadAllTextAsync(metaPath, ct).ConfigureAwait(false);
            var versionInfo = JsonSerializer.Deserialize<DocumentVersionInfo>(metaJson, SerializerOptions)
                ?? throw new InvalidDataException($"Corrupt version metadata for '{versionId}'.");

            if (File.Exists(localPath))
            {
                byte[] currentBytes = await File.ReadAllBytesAsync(localPath, ct).ConfigureAwait(false);
                await SaveVersionCoreAsync(pathKey, localPath, currentBytes, "PreRestore", ct).ConfigureAwait(false);
            }

            string? targetDir = Path.GetDirectoryName(localPath);
            if (!string.IsNullOrWhiteSpace(targetDir))
            {
                Directory.CreateDirectory(targetDir);
            }

            string targetTemp = localPath + ".tmp";
            await File.WriteAllBytesAsync(targetTemp, versionBytes, ct).ConfigureAwait(false);
            File.Move(targetTemp, localPath, overwrite: true);

            return versionInfo;
        }
        finally
        {
            gate.Release();
        }
    }

    private async Task<DocumentVersionInfo> SaveVersionCoreAsync(
        string pathKey,
        string localPath,
        ReadOnlyMemory<byte> docxBytes,
        string reason,
        CancellationToken ct)
    {
        string docDir = Path.Combine(_versionsDirectory, pathKey);
        Directory.CreateDirectory(docDir);

        DateTimeOffset createdUtc = NextTimestampUtc();
        string versionId = $"{createdUtc.UtcDateTime:yyyyMMddTHHmmssfffffffZ}_{Guid.NewGuid():N}";
        string sha256 = Convert.ToHexString(SHA256.HashData(docxBytes.Span)).ToLowerInvariant();
        var info = new DocumentVersionInfo(
            VersionId: versionId,
            LocalPath: localPath,
            CreatedUtc: createdUtc,
            Sha256: sha256,
            ByteLength: docxBytes.Length,
            Reason: reason);

        string docxPath = Path.Combine(docDir, $"{versionId}.docx");
        string docxTempPath = docxPath + ".tmp";
        await WriteAllBytesAsync(docxTempPath, docxBytes, ct).ConfigureAwait(false);
        File.Move(docxTempPath, docxPath, overwrite: true);

        string metaPath = Path.Combine(docDir, $"{versionId}.json");
        string metaTempPath = metaPath + ".tmp";
        string json = JsonSerializer.Serialize(info, SerializerOptions);
        await File.WriteAllTextAsync(metaTempPath, json, ct).ConfigureAwait(false);
        File.Move(metaTempPath, metaPath, overwrite: true);

        PruneOldVersions(docDir);
        return info;
    }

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

    private static List<DocumentVersionInfo> LoadVersionsUnlocked(string docDir)
    {
        var list = new List<DocumentVersionInfo>();
        foreach (string metaFile in Directory.EnumerateFiles(docDir, "*.json", SearchOption.TopDirectoryOnly))
        {
            string versionId = Path.GetFileNameWithoutExtension(metaFile);
            string docxFile = Path.Combine(docDir, $"{versionId}.docx");
            if (!File.Exists(docxFile))
            {
                continue;
            }

            try
            {
                string json = File.ReadAllText(metaFile);
                var info = JsonSerializer.Deserialize<DocumentVersionInfo>(json, SerializerOptions);
                if (info is not null)
                {
                    list.Add(info);
                }
            }
            catch (Exception ex) when (ex is JsonException or IOException)
            {
                // Ignore corrupt or concurrently removed sidecar files rather than breaking version listing.
            }
        }

        list.Sort(static (a, b) =>
        {
            int cmp = b.CreatedUtc.CompareTo(a.CreatedUtc);
            return cmp != 0 ? cmp : string.CompareOrdinal(b.VersionId, a.VersionId);
        });
        return list;
    }

    private static void PruneOldVersions(string docDir)
    {
        var versions = LoadVersionsUnlocked(docDir);
        for (int i = MaxVersionsPerDocument; i < versions.Count; i++)
        {
            string id = versions[i].VersionId;
            DeleteIfExists(Path.Combine(docDir, $"{id}.docx"));
            DeleteIfExists(Path.Combine(docDir, $"{id}.json"));
        }
    }

    private static void DeleteIfExists(string path)
    {
        if (File.Exists(path))
        {
            File.Delete(path);
        }
    }

    private static string ComputePathKey(string localPath)
    {
        string normalized = Path.GetFullPath(localPath).ToLowerInvariant();
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(normalized));
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    private static void ValidateVersionId(string versionId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(versionId);
        if (versionId.Contains("..", StringComparison.Ordinal) ||
            versionId.IndexOfAny(['/', '\\']) >= 0 ||
            versionId.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
        {
            throw new ArgumentException("Invalid version identifier.", nameof(versionId));
        }
    }

    private static DateTimeOffset NextTimestampUtc()
    {
        while (true)
        {
            long now = DateTimeOffset.UtcNow.UtcTicks;
            long prev = Volatile.Read(ref _lastUtcTicks);
            long next = now > prev ? now : prev + 1;
            if (Interlocked.CompareExchange(ref _lastUtcTicks, next, prev) == prev)
            {
                return new DateTimeOffset(next, TimeSpan.Zero);
            }
        }
    }
}
