using System.Text;
using DocuLife.Core.Storage;
using DocuLife.Sync.Engine;

namespace DocuLife.Sync.Tests;

public sealed class OfflineQueueTests
{
    private const string AccountEmail = "offline-user@gmail.com";

    [Fact]
    public async Task OfflineEditsOnThreeFiles_PersistAcrossQueueStoreReopen_ThenFlushOnReconnect()
    {
        using var harness = new SyncTestHarness(initiallyOnline: true);
        await harness.SeedAccountAsync(AccountEmail);

        string[] paths =
        [
            harness.CreateLocalDoc("File1.docx", "file1-v1"),
            harness.CreateLocalDoc("File2.docx", "file2-v1"),
            harness.CreateLocalDoc("File3.docx", "file3-v1")
        ];

        foreach (string path in paths)
        {
            await harness.Engine.EnableSyncAsync(path, AccountEmail);
            Assert.Equal(FileSyncState.Synced, harness.DocumentIndex.GetByLocalPath(path)!.SyncState);
        }

        // Go offline and edit all 3 sync-enabled files.
        harness.Network.SetOnline(false);

        File.WriteAllText(paths[0], "file1-v2-offline");
        File.WriteAllText(paths[1], "file2-v2-offline");
        File.WriteAllText(paths[2], "file3-v2-offline");

        harness.Engine.SchedulePush(paths[0]);
        await harness.Engine.SyncFileNowAsync(paths[1]);
        harness.Engine.SchedulePush(paths[2]);

        foreach (string path in paths)
        {
            DocumentRecord pendingRecord = harness.DocumentIndex.GetByLocalPath(path)!;
            Assert.Equal(FileSyncState.Pending, pendingRecord.SyncState);
        }

        // Verify SQLite persistence across a brand new SqliteSyncQueueStore instance.
        var reopenedQueueStore = new SqliteSyncQueueStore(harness.Paths);
        reopenedQueueStore.Initialize();
        IReadOnlyList<SyncQueueItem> persistedItems = reopenedQueueStore.GetAll();
        Assert.Equal(3, persistedItems.Count);
        foreach (string path in paths)
        {
            Assert.Contains(persistedItems, item => string.Equals(item.LocalPath, path, StringComparison.OrdinalIgnoreCase));
        }

        // Reconnect: NetworkStatusProvider.OnlineChanged triggers FlushQueueAsync automatically.
        int uploadedCount = 0;
        var allFlushed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.DriveClient.BeforeUploadHook = (_, _) =>
        {
            if (Interlocked.Increment(ref uploadedCount) >= 3)
            {
                allFlushed.TrySetResult();
            }
        };

        harness.Network.SetOnline(true);
        await allFlushed.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // Wait briefly for post-upload DB commit & queue removal to settle.
        DateTime deadline = DateTime.UtcNow.AddSeconds(5);
        while (DateTime.UtcNow < deadline && harness.QueueStore.GetAll().Count > 0)
        {
            await Task.Delay(25);
        }

        Assert.Empty(harness.QueueStore.GetAll());
        for (int i = 0; i < paths.Length; i++)
        {
            DocumentRecord synced = harness.DocumentIndex.GetByLocalPath(paths[i])!;
            Assert.Equal(FileSyncState.Synced, synced.SyncState);
            byte[] remoteBytes = harness.DriveClient.GetStoredBytes(synced.DriveFileId!);
            Assert.Equal($"file{i + 1}-v2-offline", Encoding.UTF8.GetString(remoteBytes));
        }
    }

    [Fact]
    public void ExponentialBackoff_Follows5s15s45s120s300sSchedule_AndGatesDueItems()
    {
        Assert.Equal(TimeSpan.FromSeconds(5), SqliteSyncQueueStore.GetBackoffDelay(0));
        Assert.Equal(TimeSpan.FromSeconds(15), SqliteSyncQueueStore.GetBackoffDelay(1));
        Assert.Equal(TimeSpan.FromSeconds(45), SqliteSyncQueueStore.GetBackoffDelay(2));
        Assert.Equal(TimeSpan.FromSeconds(120), SqliteSyncQueueStore.GetBackoffDelay(3));
        Assert.Equal(TimeSpan.FromSeconds(300), SqliteSyncQueueStore.GetBackoffDelay(4));
        Assert.Equal(TimeSpan.FromSeconds(300), SqliteSyncQueueStore.GetBackoffDelay(5));

        using var harness = new SyncTestHarness();
        string localPath = harness.CreateLocalDoc("Backoff.docx", "data");
        harness.QueueStore.Enqueue(localPath, AccountEmail);

        int[] expectedSeconds = [5, 15, 45, 120, 300, 300];
        DateTimeOffset t0 = new(2026, 12, 6, 12, 0, 0, TimeSpan.Zero);

        for (int i = 0; i < expectedSeconds.Length; i++)
        {
            SyncQueueItem current = Assert.Single(harness.QueueStore.GetAll());
            Assert.Equal(i, current.RetryCount);

            harness.QueueStore.MarkRetryFailed(current.Id, $"Transient error #{i + 1}", t0);
            SyncQueueItem updated = Assert.Single(harness.QueueStore.GetAll());
            Assert.Equal(i + 1, updated.RetryCount);
            Assert.Equal(t0.AddSeconds(expectedSeconds[i]), updated.NextRetryUtc);

            Assert.Empty(harness.QueueStore.GetDueItems(t0.AddSeconds(expectedSeconds[i] - 1)));
            Assert.Single(harness.QueueStore.GetDueItems(t0.AddSeconds(expectedSeconds[i])));
        }
    }
}
