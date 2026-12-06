using DocuLife.Core.Settings;

namespace DocuLife.Core.Licensing;

public enum TrialState
{
    ActiveTrial,
    ExpiredReadOnly,
    Licensed
}

public sealed record TrialStatus(
    TrialState State,
    int DaysRemaining,
    bool CanEdit,
    bool CanExport,
    DateTimeOffset TrialEndsUtc);

public interface ITrialService
{
    TrialStatus GetStatus(DateTimeOffset? nowUtc = null);
    void ActivateLicense(string receiptOrKey);
}

public sealed class TrialService : ITrialService
{
    public static readonly TimeSpan TrialDuration = TimeSpan.FromDays(7);

    private readonly ISettingsStore _settingsStore;
    private readonly Lock _sync = new();

    public TrialService(ISettingsStore settingsStore)
    {
        ArgumentNullException.ThrowIfNull(settingsStore);
        _settingsStore = settingsStore;
    }

    public TrialStatus GetStatus(DateTimeOffset? nowUtc = null)
    {
        DateTimeOffset now = nowUtc ?? DateTimeOffset.UtcNow;

        lock (_sync)
        {
            AppSettings settings = _settingsStore.Load();
            DateTimeOffset firstLaunch;
            if (settings.FirstLaunchUtc is null)
            {
                firstLaunch = now;
                settings = settings with { FirstLaunchUtc = firstLaunch };
                _settingsStore.Save(settings);
            }
            else
            {
                firstLaunch = settings.FirstLaunchUtc.Value;
            }

            DateTimeOffset trialEnds = firstLaunch + TrialDuration;

            if (settings.IsLicensed)
            {
                return new TrialStatus(
                    State: TrialState.Licensed,
                    DaysRemaining: 0,
                    CanEdit: true,
                    CanExport: true,
                    TrialEndsUtc: trialEnds);
            }

            TimeSpan elapsed = now - firstLaunch;
            if (elapsed >= TrialDuration)
            {
                return new TrialStatus(
                    State: TrialState.ExpiredReadOnly,
                    DaysRemaining: 0,
                    CanEdit: false,
                    CanExport: true,
                    TrialEndsUtc: trialEnds);
            }

            TimeSpan remaining = trialEnds - now;
            int daysRemaining = Math.Clamp((int)Math.Ceiling(remaining.TotalDays), 1, (int)TrialDuration.TotalDays);
            return new TrialStatus(
                State: TrialState.ActiveTrial,
                DaysRemaining: daysRemaining,
                CanEdit: true,
                CanExport: true,
                TrialEndsUtc: trialEnds);
        }
    }

    public void ActivateLicense(string receiptOrKey)
    {
        if (string.IsNullOrWhiteSpace(receiptOrKey))
        {
            throw new ArgumentException("License receipt or key cannot be empty.", nameof(receiptOrKey));
        }

        lock (_sync)
        {
            AppSettings settings = _settingsStore.Load();
            AppSettings updated = settings with
            {
                FirstLaunchUtc = settings.FirstLaunchUtc ?? DateTimeOffset.UtcNow,
                IsLicensed = true,
                LicenseReceipt = receiptOrKey.Trim()
            };
            _settingsStore.Save(updated);
        }
    }
}
