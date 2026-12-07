using System.Text;
using DocuLife.Core.Storage;
using DocuLife.Sync.Auth;
using DocuLife.Sync.Drive;
using DocuLife.Sync.Engine;

namespace DocuLife.Sync.Tests;

public sealed class SyncEngineTests
{
    private const string AccountEmail = "alice@gmail.com";

    [Fact]
    public async Task SyncFileNow_UnchangedLocalAndRemote_ReturnsNoneAndLeavesBytesIntact()
    {
        using var harness = new SyncTestHarness();
        await harness.SeedAccountAsync(AccountEmail);

        string localPath = harness.CreateLocalDoc("Plan.docx", "v1-content");
        await harness.Engine.EnableSyncAsync(localPath, AccountEmail);

        DocumentRecord before = harness.DocumentIndex.GetByLocalPath(localPath)!;
        SyncAction action = await harness.Engine.SyncFileNowAsync(localPath);

        Assert.Equal(SyncAction.None, action);
        DocumentRecord after = harness.DocumentIndex.GetByLocalPath(localPath)!;
        Assert.Equal(FileSyncState.Synced, after.SyncState);
        Assert.Equal(before.LastSyncedRevisionId, after.LastSyncedRevisionId);
        Assert.Equal("v1-content", File.ReadAllText(localPath));
    }

    [Fact]
    public async Task SyncFileNow_LocalChangedOnly_UploadsNewRevisionAndMarksSynced()
    {
        using var harness = new SyncTestHarness();
        await harness.SeedAccountAsync(AccountEmail);

        string localPath = harness.CreateLocalDoc("Notes.docx", "initial");
        await harness.Engine.EnableSyncAsync(localPath, AccountEmail);

        DocumentRecord enabled = harness.DocumentIndex.GetByLocalPath(localPath)!;
        Assert.NotNull(enabled.DriveFileId);

        File.WriteAllText(localPath, "edited-locally");
        SyncAction action = await harness.Engine.SyncFileNowAsync(localPath);

        Assert.Equal(SyncAction.Upload, action);
        DocumentRecord synced = harness.DocumentIndex.GetByLocalPath(localPath)!;
        Assert.Equal(FileSyncState.Synced, synced.SyncState);
        Assert.NotEqual(enabled.LastSyncedRevisionId, synced.LastSyncedRevisionId);
        Assert.Equal("edited-locally", Encoding.UTF8.GetString(harness.DriveClient.GetStoredBytes(enabled.DriveFileId!)));
    }

    [Fact]
    public async Task SyncFileNow_RemoteChangedOnly_DownloadsSavesPreSyncPullAndRaisesEvent()
    {
        using var harness = new SyncTestHarness();
        await harness.SeedAccountAsync(AccountEmail);

        string localPath = harness.CreateLocalDoc("Budget.docx", "local-original");
        await harness.Engine.EnableSyncAsync(localPath, AccountEmail);
        DocumentRecord record = harness.DocumentIndex.GetByLocalPath(localPath)!;

        harness.DriveClient.SimulateRemoteEdit(AccountEmail, record.DriveFileId!, Encoding.UTF8.GetBytes("remote-v2"));

        DocumentSyncedEventArgs? eventArgs = null;
        harness.Engine.DocumentUpdatedFromRemote += (_, e) => eventArgs = e;

        SyncAction action = await harness.Engine.SyncFileNowAsync(localPath, isOpenTabDirty: false);

        Assert.Equal(SyncAction.Download, action);
        Assert.Equal("remote-v2", File.ReadAllText(localPath));
        Assert.NotNull(eventArgs);
        Assert.Equal(localPath, eventArgs!.LocalPath);
        Assert.Equal(record.DriveFileId, eventArgs.DriveFileId);
        Assert.Equal(SyncAction.Download, eventArgs.Action);

        IReadOnlyList<DocumentVersionInfo> versions = harness.VersionHistory.GetVersions(localPath);
        DocumentVersionInfo preSync = Assert.Single(versions);
        Assert.Equal("PreSyncPull", preSync.Reason);
        byte[] preserved = await harness.VersionHistory.ReadVersionAsync(localPath, preSync.VersionId);
        Assert.Equal("local-original", Encoding.UTF8.GetString(preserved));
    }

    [Fact]
    public async Task SyncFileNow_BothLocalAndRemoteChanged_PreservesBothAndRaisesConflict()
    {
        using var harness = new SyncTestHarness();
        await harness.SeedAccountAsync(AccountEmail);

        string localPath = harness.CreateLocalDoc("Proposal.docx", "base");
        await harness.Engine.EnableSyncAsync(localPath, AccountEmail);
        DocumentRecord record = harness.DocumentIndex.GetByLocalPath(localPath)!;

        File.WriteAllText(localPath, "local-branch");
        harness.DriveClient.SimulateRemoteEdit(AccountEmail, record.DriveFileId!, Encoding.UTF8.GetBytes("remote-branch"));

        SyncConflictEventArgs? conflict = null;
        harness.Engine.ConflictDetected += (_, e) => conflict = e;

        SyncAction action = await harness.Engine.SyncFileNowAsync(localPath);

        Assert.Equal(SyncAction.ConflictKeepBoth, action);
        Assert.NotNull(conflict);
        Assert.True(File.Exists(conflict!.ConflictCopyPath));
        Assert.Equal("local-branch", File.ReadAllText(localPath));
        Assert.Equal("remote-branch", File.ReadAllText(conflict.ConflictCopyPath));
        Assert.Equal(FileSyncState.Conflict, harness.DocumentIndex.GetByLocalPath(localPath)!.SyncState);
    }

    [Fact]
    public async Task SyncFileNow_PreUploadRevisionMoves_DetectsRaceAndKeepsBothInsteadOfOverwriting()
    {
        using var harness = new SyncTestHarness();
        await harness.SeedAccountAsync(AccountEmail);

        string localPath = harness.CreateLocalDoc("Race.docx", "base");
        await harness.Engine.EnableSyncAsync(localPath, AccountEmail);
        DocumentRecord record = harness.DocumentIndex.GetByLocalPath(localPath)!;
        string driveId = record.DriveFileId!;

        File.WriteAllText(localPath, "local-race-edit");

        int targetCallCount = 0;
        harness.DriveClient.OnGetMetadataHook = (id, _) =>
        {
            if (id != driveId)
            {
                return;
            }

            targetCallCount++;
            // 1st call inside SyncLockedCoreAsync is initial check; 2nd call is pre-upload check.
            if (targetCallCount == 2)
            {
                harness.DriveClient.SimulateRemoteEdit(AccountEmail, driveId, Encoding.UTF8.GetBytes("concurrent-remote-edit"));
            }
        };

        SyncConflictEventArgs? conflict = null;
        harness.Engine.ConflictDetected += (_, e) => conflict = e;

        SyncAction action = await harness.Engine.SyncFileNowAsync(localPath);

        Assert.Equal(SyncAction.ConflictKeepBoth, action);
        Assert.NotNull(conflict);
        Assert.Equal("local-race-edit", File.ReadAllText(localPath));
        Assert.Equal("concurrent-remote-edit", File.ReadAllText(conflict!.ConflictCopyPath));
        // Remote Drive content must NOT have been overwritten by local bytes.
        Assert.Equal("concurrent-remote-edit", Encoding.UTF8.GetString(harness.DriveClient.GetStoredBytes(driveId)));
    }

    [Fact]
    public async Task OpenTabDirtyGuard_RemoteChangeWhenDirty_SavesConflictCopyWithoutClobberingLocalFile()
    {
        using var harness = new SyncTestHarness();
        await harness.SeedAccountAsync(AccountEmail);

        string localPath = harness.CreateLocalDoc("DirtyGuard.docx", "saved-v1");
        await harness.Engine.EnableSyncAsync(localPath, AccountEmail);
        DocumentRecord record = harness.DocumentIndex.GetByLocalPath(localPath)!;

        harness.DriveClient.SimulateRemoteEdit(AccountEmail, record.DriveFileId!, Encoding.UTF8.GetBytes("remote-v2"));

        bool updatedFromRemoteRaised = false;
        SyncConflictEventArgs? conflict = null;
        harness.Engine.DocumentUpdatedFromRemote += (_, _) => updatedFromRemoteRaised = true;
        harness.Engine.ConflictDetected += (_, e) => conflict = e;

        // Establish initial change page token, then mutate remotely again so PullChangesAsync triggers sync.
        await harness.Engine.PullChangesAsync(isOpenTabDirty: _ => true);

        Assert.False(updatedFromRemoteRaised);
        Assert.NotNull(conflict);
        Assert.Equal("saved-v1", File.ReadAllText(localPath));
        Assert.Equal("remote-v2", File.ReadAllText(conflict!.ConflictCopyPath));
        Assert.Empty(harness.VersionHistory.GetVersions(localPath));
    }

    [Fact]
    public async Task OpenFromDrive_DocxEnablesSync_WhileNativeGoogleDocExportsAndNeverAutoOverwrites()
    {
        using var harness = new SyncTestHarness();
        await harness.SeedAccountAsync(AccountEmail);

        harness.DriveClient.SeedFile(
            AccountEmail,
            "drv-docx-1",
            "TeamDoc.docx",
            Encoding.UTF8.GetBytes("drive-docx-bytes"),
            isNativeGoogleDoc: false,
            parentFolderId: "fld-1");

        harness.DriveClient.SeedFile(
            AccountEmail,
            "drv-gdoc-1",
            "Meeting Notes",
            Encoding.UTF8.GetBytes("exported-gdoc-bytes"),
            isNativeGoogleDoc: true,
            parentFolderId: "fld-1");

        string targetDir = Path.Combine(harness.DocsDirectory, "opened");

        DocumentRecord docxRecord = await harness.Engine.OpenFromDriveAsync(
            AccountEmail,
            new PickedDriveFile("drv-docx-1", "TeamDoc.docx", FakeDriveClient.DocxMimeType, IsNativeGoogleDoc: false),
            targetDir);

        Assert.True(docxRecord.SyncEnabled);
        Assert.False(docxRecord.IsNativeGoogleDoc);
        Assert.Equal(FileSyncState.Synced, docxRecord.SyncState);
        Assert.Equal("drive-docx-bytes", File.ReadAllText(docxRecord.LocalPath));

        DocumentRecord gdocRecord = await harness.Engine.OpenFromDriveAsync(
            AccountEmail,
            new PickedDriveFile("drv-gdoc-1", "Meeting Notes", FakeDriveClient.GoogleDocMimeType, IsNativeGoogleDoc: true),
            targetDir);

        Assert.True(gdocRecord.IsNativeGoogleDoc);
        Assert.EndsWith(".docx", gdocRecord.LocalPath, StringComparison.OrdinalIgnoreCase);
        Assert.Equal("exported-gdoc-bytes", File.ReadAllText(gdocRecord.LocalPath));

        // Editing local exported .docx must NEVER auto-overwrite the native Google Doc.
        File.WriteAllText(gdocRecord.LocalPath, "local-edits-to-exported-gdoc");
        SyncAction gdocSync = await harness.Engine.SyncFileNowAsync(gdocRecord.LocalPath);
        Assert.Equal(SyncAction.None, gdocSync);
        Assert.Equal("exported-gdoc-bytes", Encoding.UTF8.GetString(harness.DriveClient.GetStoredBytes("drv-gdoc-1")));
    }

    [Fact]
    public async Task AlsoMakeGoogleDocsCopy_And_ReplaceGoogleDoc_ExplicitActionsUpdateDrive()
    {
        using var harness = new SyncTestHarness();
        await harness.SeedAccountAsync(AccountEmail);
        harness.DriveClient.SeedFolder(AccountEmail, "fld-work", "Work");

        string localPath = harness.CreateLocalDoc("Deck.docx", "local-deck-bytes");

        string copyId = await harness.Engine.AlsoMakeGoogleDocsCopyAsync(localPath, AccountEmail, "fld-work");
        DriveFileMetadata? copyMeta = harness.DriveClient.TryGetMetadata(copyId);
        Assert.NotNull(copyMeta);
        Assert.True(copyMeta!.IsNativeGoogleDoc);
        Assert.Equal("fld-work", copyMeta.ParentFolderId);
        Assert.Equal("local-deck-bytes", Encoding.UTF8.GetString(harness.DriveClient.GetStoredBytes(copyId)));

        File.WriteAllText(localPath, "updated-deck-bytes");
        await harness.Engine.ReplaceGoogleDocAsync(localPath, AccountEmail, copyId);

        DriveFileMetadata? replacedMeta = harness.DriveClient.TryGetMetadata(copyId);
        Assert.NotNull(replacedMeta);
        Assert.NotEqual(copyMeta.HeadRevisionId, replacedMeta!.HeadRevisionId);
        Assert.Equal("updated-deck-bytes", Encoding.UTF8.GetString(harness.DriveClient.GetStoredBytes(copyId)));
        Assert.True(harness.DocumentIndex.GetByLocalPath(localPath)!.IsNativeGoogleDoc);
    }

    [Fact]
    public async Task PullChangesAsync_IncrementalChangeFeed_DownloadsChangedFiles()
    {
        using var harness = new SyncTestHarness();
        await harness.SeedAccountAsync(AccountEmail);

        string docA = harness.CreateLocalDoc("A.docx", "a-1");
        string docB = harness.CreateLocalDoc("B.docx", "b-1");
        await harness.Engine.EnableSyncAsync(docA, AccountEmail);
        await harness.Engine.EnableSyncAsync(docB, AccountEmail);

        // First call initializes the change page token.
        await harness.Engine.PullChangesAsync();
        Assert.False(string.IsNullOrWhiteSpace(harness.QueueStore.GetChangePageToken(AccountEmail)));

        DocumentRecord recB = harness.DocumentIndex.GetByLocalPath(docB)!;
        harness.DriveClient.SimulateRemoteEdit(AccountEmail, recB.DriveFileId!, Encoding.UTF8.GetBytes("b-2-remote"));

        List<string> updatedPaths = [];
        harness.Engine.DocumentUpdatedFromRemote += (_, e) => updatedPaths.Add(e.LocalPath);

        await harness.Engine.PullChangesAsync();

        Assert.Single(updatedPaths, docB);
        Assert.Equal("a-1", File.ReadAllText(docA));
        Assert.Equal("b-2-remote", File.ReadAllText(docB));
    }

    [Fact]
    public async Task SchedulePush_DebouncesMultipleEdits_AndDisableSyncStopsSyncAndCleansQueue()
    {
        using var harness = new SyncTestHarness(debounceDelay: TimeSpan.FromMilliseconds(120));
        await harness.SeedAccountAsync(AccountEmail);

        string localPath = harness.CreateLocalDoc("Debounce.docx", "v0");
        await harness.Engine.EnableSyncAsync(localPath, AccountEmail);
        string driveId = harness.DocumentIndex.GetByLocalPath(localPath)!.DriveFileId!;

        int uploadCount = 0;
        var uploaded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.DriveClient.BeforeUploadHook = (_, existingId) =>
        {
            if (existingId == driveId && Interlocked.Increment(ref uploadCount) == 1)
            {
                uploaded.TrySetResult();
            }
        };

        File.WriteAllText(localPath, "v1");
        harness.Engine.SchedulePush(localPath);
        File.WriteAllText(localPath, "v2");
        harness.Engine.SchedulePush(localPath);
        File.WriteAllText(localPath, "v3");
        harness.Engine.SchedulePush(localPath);

        await uploaded.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await Task.Delay(180);

        Assert.Equal(1, uploadCount);
        Assert.Equal("v3", Encoding.UTF8.GetString(harness.DriveClient.GetStoredBytes(driveId)));

        // Queue something offline, then DisableSyncAsync -> queue entry cleared and sync stopped.
        harness.Network.SetOnline(false);
        File.WriteAllText(localPath, "v4-offline");
        harness.Engine.SchedulePush(localPath);
        Assert.Single(harness.QueueStore.GetAll());

        await harness.Engine.DisableSyncAsync(localPath);

        Assert.Empty(harness.QueueStore.GetAll());
        DocumentRecord disabled = harness.DocumentIndex.GetByLocalPath(localPath)!;
        Assert.False(disabled.SyncEnabled);
        Assert.Equal(FileSyncState.LocalOnly, disabled.SyncState);

        harness.Network.SetOnline(true);
        Assert.Equal(SyncAction.None, await harness.Engine.SyncFileNowAsync(localPath));
        Assert.Equal("v3", Encoding.UTF8.GetString(harness.DriveClient.GetStoredBytes(driveId)));
    }
}
