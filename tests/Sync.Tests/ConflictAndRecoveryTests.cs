using System.Text;
using DocuLife.Core.Storage;

namespace DocuLife.Sync.Tests;

public sealed class ConflictAndRecoveryTests
{
    private const string AccountEmail = "conflict-user@gmail.com";

    [Fact]
    public async Task ConflictCopyNaming_UsesGoogleCopyIsoDate_AndIncrementsCollisionSuffix()
    {
        using var harness = new SyncTestHarness();
        await harness.SeedAccountAsync(AccountEmail);

        string localPath = harness.CreateLocalDoc("Report.docx", "v1-base");
        await harness.Engine.EnableSyncAsync(localPath, AccountEmail);
        DocumentRecord record = harness.DocumentIndex.GetByLocalPath(localPath)!;
        string driveId = record.DriveFileId!;

        string todayIso = DateOnly.FromDateTime(DateTime.UtcNow).ToString("yyyy-MM-dd");
        string expectedFirstConflict = Path.Combine(
            harness.DocsDirectory,
            $"Report (Google copy {todayIso}).docx");
        string expectedSecondConflict = Path.Combine(
            harness.DocsDirectory,
            $"Report (Google copy {todayIso}) (2).docx");

        // First two-sided conflict.
        File.WriteAllText(localPath, "local-edit-1");
        harness.DriveClient.SimulateRemoteEdit(AccountEmail, driveId, Encoding.UTF8.GetBytes("remote-edit-1"));

        SyncAction firstAction = await harness.Engine.SyncFileNowAsync(localPath);
        Assert.Equal(SyncAction.ConflictKeepBoth, firstAction);
        Assert.True(File.Exists(expectedFirstConflict));
        Assert.Equal("local-edit-1", File.ReadAllText(localPath));
        Assert.Equal("remote-edit-1", File.ReadAllText(expectedFirstConflict));

        // Second two-sided conflict on the same day when first conflict copy already exists.
        File.WriteAllText(localPath, "local-edit-2");
        harness.DriveClient.SimulateRemoteEdit(AccountEmail, driveId, Encoding.UTF8.GetBytes("remote-edit-2"));

        SyncAction secondAction = await harness.Engine.SyncFileNowAsync(localPath);
        Assert.Equal(SyncAction.ConflictKeepBoth, secondAction);
        Assert.True(File.Exists(expectedSecondConflict));
        Assert.Equal("local-edit-2", File.ReadAllText(localPath));
        Assert.Equal("remote-edit-1", File.ReadAllText(expectedFirstConflict));
        Assert.Equal("remote-edit-2", File.ReadAllText(expectedSecondConflict));
    }

    [Fact]
    public async Task ZeroDataLoss_RemoteDownloadPreservesPriorLocalBytesInPreSyncPullVersionHistory()
    {
        using var harness = new SyncTestHarness();
        await harness.SeedAccountAsync(AccountEmail);

        string localPath = harness.CreateLocalDoc("Manuscript.docx", "chapter-1-local");
        await harness.Engine.EnableSyncAsync(localPath, AccountEmail);
        DocumentRecord record = harness.DocumentIndex.GetByLocalPath(localPath)!;

        harness.DriveClient.SimulateRemoteEdit(AccountEmail, record.DriveFileId!, Encoding.UTF8.GetBytes("chapter-1-and-2-remote"));

        SyncAction action = await harness.Engine.SyncFileNowAsync(localPath, isOpenTabDirty: false);

        Assert.Equal(SyncAction.Download, action);
        Assert.Equal("chapter-1-and-2-remote", File.ReadAllText(localPath));

        IReadOnlyList<DocumentVersionInfo> versions = harness.VersionHistory.GetVersions(localPath);
        DocumentVersionInfo snapshot = Assert.Single(versions);
        Assert.Equal("PreSyncPull", snapshot.Reason);

        byte[] priorLocalBytes = await harness.VersionHistory.ReadVersionAsync(localPath, snapshot.VersionId);
        Assert.Equal("chapter-1-local", Encoding.UTF8.GetString(priorLocalBytes));
    }
}
