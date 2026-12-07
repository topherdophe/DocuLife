using System.ComponentModel;
using System.Diagnostics;
using System.Windows;
using System.Windows.Media;
using DocuLife.App.Services;
using DocuLife.Core.Settings;
using DocuLife.Sync;
using DocuLife.Sync.Auth;
using Serilog;

namespace DocuLife.App.Views;

public partial class AccountsDialog : Window
{
    private readonly IAccountTokenStore _tokenStore;
    private readonly IGoogleAuthService _authService;
    private readonly IOAuthConfigProvider _configProvider;
    private CancellationTokenSource? _signInCts;
    private string? _blockedClientId;
    private List<AccountRowItem> _rows = [];
    private bool _isBusy;

    public AccountsDialog(
        IAccountTokenStore tokenStore,
        IGoogleAuthService authService,
        IOAuthConfigProvider configProvider,
        AppThemePreference theme)
    {
        _tokenStore = tokenStore ?? throw new ArgumentNullException(nameof(tokenStore));
        _authService = authService ?? throw new ArgumentNullException(nameof(authService));
        _configProvider = configProvider ?? throw new ArgumentNullException(nameof(configProvider));

        InitializeComponent();
        if (MicaHelper.IsDarkEffective(theme))
        {
            Resources["ReauthWarningBrush"] = new SolidColorBrush(Color.FromRgb(0xFB, 0xBF, 0x24));
        }

        MicaHelper.ApplyWindowBackdrop(this, theme);
        RefreshAccounts();
    }

    public bool AccountsChanged { get; private set; }

    public void ShowAdminBlocked(string clientId, string? message = null)
    {
        _blockedClientId = clientId;
        AdminBlockedMessageText.Text = string.IsNullOrWhiteSpace(message)
            ? SyncRules.FormatAdminBlockedMessage(clientId)
            : message;
        AdminBlockedBanner.Visibility = Visibility.Visible;
    }

    private void RefreshAccounts()
    {
        IReadOnlyList<GoogleAccountRecord> accounts = _tokenStore.GetAccounts();
        _rows = accounts.Select(a => new AccountRowItem(a, !_isBusy)).ToList();
        AccountsList.ItemsSource = _rows;
        EmptyStateText.Visibility = _rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void SetBusy(bool isBusy)
    {
        _isBusy = isBusy;
        SignInButton.IsEnabled = !isBusy;
        foreach (AccountRowItem row in _rows)
        {
            row.IsActionEnabled = !isBusy;
        }
    }

    private async void OnSignInClick(object sender, RoutedEventArgs e)
    {
        await RunSignInAsync();
    }

    private async void OnReauthAccountClick(object sender, RoutedEventArgs e)
    {
        await RunSignInAsync();
    }

    private async Task RunSignInAsync()
    {
        if (_isBusy)
        {
            return;
        }

        SetBusy(true);
        StatusBanner.Visibility = Visibility.Collapsed;
        AdminBlockedBanner.Visibility = Visibility.Collapsed;

        _signInCts?.Cancel();
        _signInCts?.Dispose();
        _signInCts = new CancellationTokenSource();

        try
        {
            ShowStatus("Waiting for Google sign-in in your default browser...");
            AuthResult result = await _authService.SignInInteractiveAsync(_signInCts.Token);

            switch (result.Status)
            {
                case AuthStatus.Succeeded when result.Account is not null:
                    AccountsChanged = true;
                    RefreshAccounts();
                    ShowStatus($"Signed in as {result.Account.Email}.");
                    break;

                case AuthStatus.AdminBlocked:
                    StatusBanner.Visibility = Visibility.Collapsed;
                    ShowAdminBlocked(
                        result.ClientId ?? _configProvider.GetConfig()?.ClientId ?? string.Empty,
                        result.Message);
                    break;

                case AuthStatus.NotConfigured:
                    ShowStatus(result.Message ?? "Google OAuth client configuration is missing.");
                    break;

                case AuthStatus.Cancelled:
                    ShowStatus(result.Message ?? "Sign-in was cancelled.");
                    break;

                default:
                    ShowStatus(result.Message ?? "Google sign-in failed.");
                    break;
            }
        }
        catch (OperationCanceledException)
        {
            ShowStatus("Sign-in cancelled.");
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Google sign-in error in AccountsDialog");
            ShowStatus($"Sign-in error: {ex.Message}");
        }
        finally
        {
            SetBusy(false);
        }
    }

    private async void OnSignOutAccountClick(object sender, RoutedEventArgs e)
    {
        if (_isBusy || sender is not FrameworkElement { Tag: AccountRowItem row })
        {
            return;
        }

        SetBusy(true);
        try
        {
            await _authService.SignOutAsync(row.Account.Email);
            AccountsChanged = true;
            RefreshAccounts();
            ShowStatus($"Signed out {row.Account.Email}.");
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Sign out failed for {Email}", row.Account.Email);
            ShowStatus($"Sign out failed: {ex.Message}");
        }
        finally
        {
            SetBusy(false);
        }
    }

    private void OnCopyClientIdClick(object sender, RoutedEventArgs e)
    {
        string clientId = _blockedClientId ?? _configProvider.GetConfig()?.ClientId ?? string.Empty;
        if (string.IsNullOrWhiteSpace(clientId))
        {
            ShowStatus("No OAuth Client ID is configured.");
            return;
        }

        try
        {
            Clipboard.SetText(clientId);
            ShowStatus($"Copied OAuth Client ID ({clientId}) to clipboard.");
        }
        catch (Exception ex)
        {
            ShowStatus($"Could not copy to clipboard: {ex.Message}");
        }
    }

    private void OnAdminGuideClick(object sender, RoutedEventArgs e)
    {
        string url = _configProvider.GetConfig()?.AdminGuideUrl ?? "https://doculife.app/admin-guide";
        try
        {
            Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            ShowStatus($"Could not open Admin Guide: {ex.Message}");
        }
    }

    private void ShowStatus(string message)
    {
        StatusBannerText.Text = message;
        StatusBanner.Visibility = Visibility.Visible;
    }

    private void OnDialogClosed(object? sender, EventArgs e)
    {
        _signInCts?.Cancel();
        _signInCts?.Dispose();
        _signInCts = null;
    }

    private sealed class AccountRowItem : INotifyPropertyChanged
    {
        private bool _isActionEnabled;

        public AccountRowItem(GoogleAccountRecord account, bool isActionEnabled)
        {
            Account = account;
            _isActionEnabled = isActionEnabled;
            AccountTypeLabel = account.IsWorkspace ? "(Google Workspace)" : "(Personal Google)";
            ReauthVisibility = account.NeedsReauth ? Visibility.Visible : Visibility.Collapsed;
            SignOutButtonAutomationId = $"AccountSignOutButton_{account.Email}";
            SignOutButtonName = $"Sign out {account.Email}";
            ReauthButtonAutomationId = $"AccountReauthButton_{account.Email}";
            ReauthButtonName = $"Re-sign in to {account.Email}";
        }

        public event PropertyChangedEventHandler? PropertyChanged;

        public GoogleAccountRecord Account { get; }
        public string AccountTypeLabel { get; }
        public Visibility ReauthVisibility { get; }
        public string SignOutButtonAutomationId { get; }
        public string SignOutButtonName { get; }
        public string ReauthButtonAutomationId { get; }
        public string ReauthButtonName { get; }

        public bool IsActionEnabled
        {
            get => _isActionEnabled;
            set
            {
                if (_isActionEnabled != value)
                {
                    _isActionEnabled = value;
                    PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsActionEnabled)));
                }
            }
        }
    }
}
