using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using DocuLife.App.Services;
using DocuLife.Core.Licensing;
using DocuLife.Core.Settings;

namespace DocuLife.App.Views;

public partial class SettingsDialog : Window
{
    private readonly ISettingsStore _settingsStore;
    private readonly ITrialService _trialService;
    private readonly FileAssociationService _fileAssociationService;
    private readonly bool _initialAssociateGdoc;

    public SettingsDialog(
        ISettingsStore settingsStore,
        ITrialService trialService,
        FileAssociationService fileAssociationService)
    {
        _settingsStore = settingsStore ?? throw new ArgumentNullException(nameof(settingsStore));
        _trialService = trialService ?? throw new ArgumentNullException(nameof(trialService));
        _fileAssociationService = fileAssociationService ?? throw new ArgumentNullException(nameof(fileAssociationService));

        InitializeComponent();

        AppSettings current = _settingsStore.Load();
        MicaHelper.ApplyWindowBackdrop(this, current.Theme);

        SelectTheme(current.Theme);
        AutosaveIntervalBox.Text = current.AutosaveIntervalSeconds.ToString(CultureInfo.InvariantCulture);
        ReopenTabsCheck.IsChecked = current.ReopenTabsOnStartup;
        _initialAssociateGdoc = current.AssociateGdocFiles;
        AssociateGdocCheck.IsChecked = current.AssociateGdocFiles;
        LicenseKeyBox.Text = current.LicenseReceipt ?? string.Empty;

        RefreshTrialStatus();
    }

    public AppSettings? UpdatedSettings { get; private set; }
    public bool LicenseChanged { get; private set; }

    private void SelectTheme(AppThemePreference theme)
    {
        string targetTag = theme.ToString();
        foreach (object item in ThemeCombo.Items)
        {
            if (item is ComboBoxItem cbi &&
                string.Equals(cbi.Tag as string, targetTag, StringComparison.OrdinalIgnoreCase))
            {
                ThemeCombo.SelectedItem = cbi;
                return;
            }
        }

        ThemeCombo.SelectedIndex = 0;
    }

    private void RefreshTrialStatus()
    {
        TrialStatus status = _trialService.GetStatus();
        TrialStatusText.Text = status.State switch
        {
            TrialState.Licensed => "Status: Licensed (Full editing & export unlocked)",
            TrialState.ExpiredReadOnly => "Status: 7-day trial expired (Read-Only + Export active)",
            _ => $"Status: Free Trial — {status.DaysRemaining} day(s) remaining (ends {status.TrialEndsUtc.ToLocalTime():d})"
        };

        if (status.State == TrialState.Licensed)
        {
            ActivateLicenseButton.IsEnabled = false;
            LicenseKeyBox.IsReadOnly = true;
        }
    }

    private void OnActivateLicenseClick(object sender, RoutedEventArgs e)
    {
        string key = LicenseKeyBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(key))
        {
            LicenseFeedbackText.Text = "Please enter a valid license receipt or key.";
            LicenseFeedbackText.Visibility = Visibility.Visible;
            return;
        }

        try
        {
            _trialService.ActivateLicense(key);
            LicenseChanged = true;
            LicenseFeedbackText.Text = "License activated successfully. Full editing unlocked.";
            LicenseFeedbackText.Visibility = Visibility.Visible;
            RefreshTrialStatus();
        }
        catch (Exception ex)
        {
            LicenseFeedbackText.Text = $"Activation failed: {ex.Message}";
            LicenseFeedbackText.Visibility = Visibility.Visible;
        }
    }

    private void OnSaveClick(object sender, RoutedEventArgs e)
    {
        if (!int.TryParse(AutosaveIntervalBox.Text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int interval) ||
            interval < 5 ||
            interval > 3600)
        {
            MessageBox.Show(
                this,
                "Autosave interval must be a whole number between 5 and 3600 seconds.",
                "Invalid Autosave Interval",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
            AutosaveIntervalBox.Focus();
            return;
        }

        AppThemePreference selectedTheme = AppThemePreference.System;
        if (ThemeCombo.SelectedItem is ComboBoxItem cbi &&
            cbi.Tag is string tag &&
            Enum.TryParse(tag, ignoreCase: true, out AppThemePreference parsed))
        {
            selectedTheme = parsed;
        }

        bool associateGdoc = AssociateGdocCheck.IsChecked == true;
        if (associateGdoc != _initialAssociateGdoc)
        {
            _fileAssociationService.SetGdocAssociation(associateGdoc);
        }

        AppSettings latest = _settingsStore.Load();
        AppSettings updated = latest with
        {
            Theme = selectedTheme,
            AutosaveIntervalSeconds = interval,
            ReopenTabsOnStartup = ReopenTabsCheck.IsChecked == true,
            AssociateGdocFiles = associateGdoc
        };

        _settingsStore.Save(updated);
        UpdatedSettings = updated;
        DialogResult = true;
    }
}
