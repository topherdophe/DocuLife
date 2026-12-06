using DocuLife.Core;
using DocuLife.Core.Licensing;
using DocuLife.Core.Settings;

namespace DocuLife.Core.Tests;

public sealed class TrialServiceTests : IDisposable
{
    private readonly string _tempRoot;
    private readonly AppPaths _paths;

    public TrialServiceTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"DocuLife_TrialTests_{Guid.NewGuid():N}");
        _paths = new AppPaths(_tempRoot);
        _paths.EnsureDirectoriesExist();
    }

    [Fact]
    public void TrialService_FirstLaunch_PersistsFirstLaunchUtcAndIsActiveTrial()
    {
        var settingsStore = new JsonSettingsStore(_paths);
        var service = new TrialService(settingsStore);
        var launchTime = new DateTimeOffset(2026, 12, 1, 9, 0, 0, TimeSpan.Zero);

        TrialStatus status = service.GetStatus(launchTime);

        Assert.Equal(TrialState.ActiveTrial, status.State);
        Assert.Equal(7, status.DaysRemaining);
        Assert.True(status.CanEdit);
        Assert.True(status.CanExport);
        Assert.Equal(launchTime.AddDays(7), status.TrialEndsUtc);

        AppSettings persisted = settingsStore.Load();
        Assert.Equal(launchTime, persisted.FirstLaunchUtc);
        Assert.False(persisted.IsLicensed);

        // Subsequent check on day 3 preserves original FirstLaunchUtc
        TrialStatus day3 = service.GetStatus(launchTime.AddDays(3));
        Assert.Equal(TrialState.ActiveTrial, day3.State);
        Assert.Equal(4, day3.DaysRemaining);
        Assert.True(day3.CanEdit);
        Assert.True(day3.CanExport);
        Assert.Equal(launchTime, settingsStore.Load().FirstLaunchUtc);
    }

    [Fact]
    public void TrialService_AtAndAfterDay7Expiry_BecomesExpiredReadOnlyWithExportEnabled()
    {
        var settingsStore = new JsonSettingsStore(_paths);
        var service = new TrialService(settingsStore);
        var launchTime = new DateTimeOffset(2026, 12, 1, 9, 0, 0, TimeSpan.Zero);

        _ = service.GetStatus(launchTime);

        TrialStatus exactDay7 = service.GetStatus(launchTime.AddDays(7));
        Assert.Equal(TrialState.ExpiredReadOnly, exactDay7.State);
        Assert.Equal(0, exactDay7.DaysRemaining);
        Assert.False(exactDay7.CanEdit);
        Assert.True(exactDay7.CanExport);
        Assert.Equal(launchTime.AddDays(7), exactDay7.TrialEndsUtc);

        TrialStatus day30 = service.GetStatus(launchTime.AddDays(30));
        Assert.Equal(TrialState.ExpiredReadOnly, day30.State);
        Assert.False(day30.CanEdit);
        Assert.True(day30.CanExport);
    }

    [Fact]
    public void TrialService_ActivateLicense_UnlocksEditingEvenAfterTrialExpiry()
    {
        var settingsStore = new JsonSettingsStore(_paths);
        var service = new TrialService(settingsStore);
        var launchTime = new DateTimeOffset(2026, 12, 1, 9, 0, 0, TimeSpan.Zero);

        _ = service.GetStatus(launchTime);
        Assert.Equal(TrialState.ExpiredReadOnly, service.GetStatus(launchTime.AddDays(10)).State);

        service.ActivateLicense("  MS-STORE-RECEIPT-2026-XYZ  ");

        TrialStatus licensed = service.GetStatus(launchTime.AddDays(10));
        Assert.Equal(TrialState.Licensed, licensed.State);
        Assert.True(licensed.CanEdit);
        Assert.True(licensed.CanExport);

        AppSettings persisted = settingsStore.Load();
        Assert.True(persisted.IsLicensed);
        Assert.Equal("MS-STORE-RECEIPT-2026-XYZ", persisted.LicenseReceipt);
    }

    [Fact]
    public void TrialService_ActivateLicense_RejectsEmptyOrWhitespaceReceipt()
    {
        var settingsStore = new JsonSettingsStore(_paths);
        var service = new TrialService(settingsStore);

        Assert.Throws<ArgumentException>(() => service.ActivateLicense(""));
        Assert.Throws<ArgumentException>(() => service.ActivateLicense("   "));
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempRoot))
        {
            Directory.Delete(_tempRoot, recursive: true);
        }
    }
}
