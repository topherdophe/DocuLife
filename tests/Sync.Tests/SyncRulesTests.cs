using DocuLife.Sync;

namespace DocuLife.Sync.Tests;

public sealed class SyncRulesTests
{
    [Theory]
    [InlineData(false, false, SyncAction.None)]
    [InlineData(true, false, SyncAction.Upload)]
    [InlineData(false, true, SyncAction.Download)]
    [InlineData(true, true, SyncAction.ConflictKeepBoth)]
    public void Decide_CoversAllFourLocalAndRemoteStates(bool localChanged, bool remoteChanged, SyncAction expected)
    {
        Assert.Equal(expected, SyncRules.Decide(localChanged, remoteChanged));
    }

    [Fact]
    public void DriveFileScope_IsStrictlyLimitedToDriveFile()
    {
        Assert.Equal("https://www.googleapis.com/auth/drive.file", SyncRules.DriveFileScope);
    }

    [Fact]
    public void BuildConflictFileName_PreservesExtensionAndIsoDate()
    {
        string result = SyncRules.BuildConflictFileName("Report.docx", new DateOnly(2026, 12, 6));
        Assert.Equal("Report (Google copy 2026-12-06).docx", result);
    }

    [Fact]
    public void FormatAdminBlockedMessage_IncludesOfflineAssuranceAndClientId()
    {
        string msg = SyncRules.FormatAdminBlockedMessage("test-client-id.apps.googleusercontent.com");
        Assert.Contains("Your organisation blocks Drive access for this app. Editing still works on this PC.", msg);
        Assert.Contains("test-client-id.apps.googleusercontent.com", msg);
    }
}
