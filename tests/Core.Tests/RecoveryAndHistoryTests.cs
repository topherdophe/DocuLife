using System.Security.Cryptography;
using System.Text;
using DocuLife.Core;
using DocuLife.Core.Storage;

namespace DocuLife.Core.Tests;

public sealed class RecoveryAndHistoryTests : IDisposable
{
    private readonly string _tempRoot;
    private readonly AppPaths _paths;

    public RecoveryAndHistoryTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"DocuLife_RecHistTests_{Guid.NewGuid():N}");
        _paths = new AppPaths(_tempRoot);
        _paths.EnsureDirectoriesExist();
    }

    [Fact]
    public async Task VersionHistoryStore_SaveOrderAndRead_WorkAtomically()
    {
        var store = new VersionHistoryStore(_paths);
        string docPath = Path.Combine(_tempRoot, "Docs", "Report.docx");

        byte[] v1Bytes = Encoding.UTF8.GetBytes("version-1-payload");
        byte[] v2Bytes = Encoding.UTF8.GetBytes("version-2-payload-updated");

        DocumentVersionInfo v1 = await store.SaveVersionAsync(docPath, v1Bytes, "ManualSave");
        DocumentVersionInfo v2 = await store.SaveVersionAsync(docPath, v2Bytes, "PreSyncPull");

        string expectedSha1 = Convert.ToHexString(SHA256.HashData(v1Bytes)).ToLowerInvariant();
        Assert.Equal(expectedSha1, v1.Sha256);
        Assert.Equal(v1Bytes.Length, v1.ByteLength);
        Assert.Equal("ManualSave", v1.Reason);
        Assert.Equal(docPath, v1.LocalPath);

        // No leftover .tmp files anywhere under VersionsDirectory
        string[] tmpFiles = Directory.GetFiles(_paths.VersionsDirectory, "*.tmp", SearchOption.AllDirectories);
        Assert.Empty(tmpFiles);

        // Newest-first ordering
        IReadOnlyList<DocumentVersionInfo> versions = store.GetVersions(docPath);
        Assert.Equal(2, versions.Count);
        Assert.Equal(v2.VersionId, versions[0].VersionId);
        Assert.Equal(v1.VersionId, versions[1].VersionId);

        Assert.Equal(v1Bytes, await store.ReadVersionAsync(docPath, v1.VersionId));
        Assert.Equal(v2Bytes, await store.ReadVersionAsync(docPath, v2.VersionId));
    }

    [Fact]
    public async Task VersionHistoryStore_PrunesToExact20Versions_RemovingOldest5()
    {
        var store = new VersionHistoryStore(_paths);
        string docPath = Path.Combine(_tempRoot, "Docs", "Retention.docx");

        var saved = new List<DocumentVersionInfo>();
        for (int i = 1; i <= 25; i++)
        {
            byte[] payload = Encoding.UTF8.GetBytes($"snapshot-{i:D2}");
            DocumentVersionInfo info = await store.SaveVersionAsync(docPath, payload, $"Save-{i}");
            saved.Add(info);
        }

        IReadOnlyList<DocumentVersionInfo> retained = store.GetVersions(docPath);
        Assert.Equal(VersionHistoryStore.MaxVersionsPerDocument, retained.Count);
        Assert.Equal(20, retained.Count);

        // Newest 20 (indices 24 down to 5) are retained in newest-first order
        for (int idx = 0; idx < 20; idx++)
        {
            DocumentVersionInfo expected = saved[24 - idx];
            Assert.Equal(expected.VersionId, retained[idx].VersionId);
            byte[] bytes = await store.ReadVersionAsync(docPath, expected.VersionId);
            Assert.Equal($"snapshot-{25 - idx:D2}", Encoding.UTF8.GetString(bytes));
        }

        // Oldest 5 (indices 0..4) were pruned from both index and disk
        for (int i = 0; i < 5; i++)
        {
            await Assert.ThrowsAsync<FileNotFoundException>(() =>
                store.ReadVersionAsync(docPath, saved[i].VersionId));
        }

        string[] docxFiles = Directory.GetFiles(_paths.VersionsDirectory, "*.docx", SearchOption.AllDirectories);
        string[] jsonFiles = Directory.GetFiles(_paths.VersionsDirectory, "*.json", SearchOption.AllDirectories);
        string[] tmpFiles = Directory.GetFiles(_paths.VersionsDirectory, "*.tmp", SearchOption.AllDirectories);
        Assert.Equal(20, docxFiles.Length);
        Assert.Equal(20, jsonFiles.Length);
        Assert.Empty(tmpFiles);
    }

    [Fact]
    public async Task VersionHistoryStore_RestoreVersion_CreatesPreRestoreSnapshotAndOverwritesTarget()
    {
        var store = new VersionHistoryStore(_paths);
        string docsDir = Path.Combine(_tempRoot, "Workspace");
        Directory.CreateDirectory(docsDir);
        string docPath = Path.Combine(docsDir, "Contract.docx");

        byte[] v1Bytes = Encoding.UTF8.GetBytes("v1-original-contract");
        byte[] currentBytes = Encoding.UTF8.GetBytes("current-edited-contract");
        await File.WriteAllBytesAsync(docPath, currentBytes);

        DocumentVersionInfo v1 = await store.SaveVersionAsync(docPath, v1Bytes, "ManualSave");

        DocumentVersionInfo restored = await store.RestoreVersionAsync(docPath, v1.VersionId);
        Assert.Equal(v1.VersionId, restored.VersionId);

        // Target file on disk now has v1 bytes
        byte[] diskBytes = await File.ReadAllBytesAsync(docPath);
        Assert.Equal(v1Bytes, diskBytes);

        // PreRestore snapshot of prior on-disk bytes was created newest-first
        IReadOnlyList<DocumentVersionInfo> versions = store.GetVersions(docPath);
        Assert.Equal(2, versions.Count);
        Assert.Equal("PreRestore", versions[0].Reason);
        Assert.Equal(currentBytes, await store.ReadVersionAsync(docPath, versions[0].VersionId));
        Assert.Equal(v1.VersionId, versions[1].VersionId);
    }

    [Fact]
    public async Task VersionHistoryStore_RestoreVersion_WhenTargetMissing_WritesFileWithoutPreRestoreSnapshot()
    {
        var store = new VersionHistoryStore(_paths);
        string docPath = Path.Combine(_tempRoot, "NewDir", "RestoredOnly.docx");

        byte[] v1Bytes = Encoding.UTF8.GetBytes("archived-content");
        DocumentVersionInfo v1 = await store.SaveVersionAsync(docPath, v1Bytes, "ManualSave");

        await store.RestoreVersionAsync(docPath, v1.VersionId);

        Assert.True(File.Exists(docPath));
        Assert.Equal(v1Bytes, await File.ReadAllBytesAsync(docPath));
        Assert.Single(store.GetVersions(docPath));
    }

    [Fact]
    public async Task RecoveryStore_SaveGetReadAndClear_WorkAtomically()
    {
        var store = new RecoveryStore(_paths);

        byte[] tab1Bytes = Encoding.UTF8.GetBytes("tab-1-unsaved-docx");
        byte[] tab2Bytes = Encoding.UTF8.GetBytes("tab-2-unsaved-docx");

        RecoveryEntry entry1 = await store.SaveRecoveryAsync("tab-1", @"C:\Docs\Alpha.docx", "Alpha.docx", tab1Bytes);
        await Task.Delay(15);
        RecoveryEntry entry2 = await store.SaveRecoveryAsync("tab-2", null, "Untitled 1", tab2Bytes);

        string expectedSha1 = Convert.ToHexString(SHA256.HashData(tab1Bytes)).ToLowerInvariant();
        Assert.Equal("tab-1", entry1.TabId);
        Assert.Equal(@"C:\Docs\Alpha.docx", entry1.OriginalPath);
        Assert.Equal("Alpha.docx", entry1.DisplayName);
        Assert.Equal(expectedSha1, entry1.Sha256);
        Assert.True(File.Exists(entry1.RecoveryFilePath));

        // No leftover .tmp files
        Assert.Empty(Directory.GetFiles(_paths.RecoveryDirectory, "*.tmp", SearchOption.AllDirectories));

        // Pending recoveries are ordered newest-first
        IReadOnlyList<RecoveryEntry> pending = store.GetPendingRecoveries();
        Assert.Equal(2, pending.Count);
        Assert.Equal("tab-2", pending[0].TabId);
        Assert.Null(pending[0].OriginalPath);
        Assert.Equal("tab-1", pending[1].TabId);

        // Read recovery bytes
        Assert.Equal(tab1Bytes, await store.ReadRecoveryBytesAsync("tab-1"));
        Assert.Equal(tab2Bytes, await store.ReadRecoveryBytesAsync("tab-2"));

        // Clear tab-1 removes only tab-1 files
        await store.ClearRecoveryAsync("tab-1");
        IReadOnlyList<RecoveryEntry> remaining = store.GetPendingRecoveries();
        Assert.Single(remaining);
        Assert.Equal("tab-2", remaining[0].TabId);
        Assert.False(File.Exists(entry1.RecoveryFilePath));
        await Assert.ThrowsAsync<FileNotFoundException>(() => store.ReadRecoveryBytesAsync("tab-1"));

        // Clear tab-2 leaves recovery directory clean
        await store.ClearRecoveryAsync("tab-2");
        Assert.Empty(store.GetPendingRecoveries());
        Assert.Empty(Directory.GetFiles(_paths.RecoveryDirectory));
    }

    [Fact]
    public async Task RecoveryStore_IgnoresMalformedMetadataAndOrphanedMetaFiles()
    {
        var store = new RecoveryStore(_paths);
        byte[] validBytes = Encoding.UTF8.GetBytes("valid-recovery");
        await store.SaveRecoveryAsync("valid-tab", null, "Valid", validBytes);

        // Malformed JSON sidecar
        await File.WriteAllTextAsync(Path.Combine(_paths.RecoveryDirectory, "corrupt.meta.json"), "{ not-valid-json");

        // Valid JSON pointing to nonexistent recovery docx
        string orphanJson = """
            {
              "TabId": "orphan",
              "OriginalPath": null,
              "DisplayName": "Orphan",
              "SavedUtc": "2026-12-06T00:00:00+00:00",
              "RecoveryFilePath": "C:\\nonexistent\\orphan.recovery.docx",
              "Sha256": "0000"
            }
            """;
        await File.WriteAllTextAsync(Path.Combine(_paths.RecoveryDirectory, "orphan.meta.json"), orphanJson);

        IReadOnlyList<RecoveryEntry> pending = store.GetPendingRecoveries();
        Assert.Single(pending);
        Assert.Equal("valid-tab", pending[0].TabId);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempRoot))
        {
            Directory.Delete(_tempRoot, recursive: true);
        }
    }
}
